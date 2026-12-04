namespace Falah.Infrastructure.Printing;

using Falah.Application.Printing;
using Falah.Domain.Audit;
using Falah.Domain.Common;
using Falah.Domain.Printing;
using Falah.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Prints a shift's closing paper again.
///
/// It creates a print job and nothing else: no shift is reopened, no expense is re-posted, no money
/// moves. The document must already exist - this reproduces it. Like an order reprint, the paper is
/// marked "إعادة طباعة" and the act is written to the audit trail, because reproducing a cash
/// document later is exactly the kind of thing a reviewer needs to see.
///
/// Replaying the same RequestId returns the job already created for it rather than queuing a second
/// one; a genuinely new press mints a new id and is a new, separately audited reprint.
/// </summary>
public sealed class ReprintDocumentHandler
{
    private readonly FalahDbContext _db;
    private readonly IAuditLog _auditLog;
    private readonly Falah.Domain.Authorization.IApprovalRegistry _approvalRegistry;
    public ReprintDocumentHandler(FalahDbContext db, IAuditLog auditLog, Falah.Domain.Authorization.IApprovalRegistry approvalRegistry)
    { _db = db; _auditLog = auditLog; _approvalRegistry = approvalRegistry; }

    public async Task<CreatePrintJobsResult> HandleAsync(ReprintDocumentRequest request, CancellationToken ct = default)
    {
        var existing = await _db.PrintJobs.AsNoTracking().Where(j => j.CreateRequestId == request.RequestId).ToListAsync(ct);
        if (existing.Count > 0)
            return new CreatePrintJobsResult(existing.Select(CreatePrintJobsHandler.ToDto).ToList(), WasReplayed: true);

        // Owner, 2026-12-02: a shift has two closing papers - the short handover paper that the close prints, and the full
        // statement that comes out only when it is asked for (the opening slip and the expense voucher are no longer printed).
        if (!Enum.TryParse<PrintDocumentKind>(request.DocumentKind, ignoreCase: true, out var kind)
            || (kind != PrintDocumentKind.ShiftClose && kind != PrintDocumentKind.ShiftHandover))
            throw new DomainException("نوع المستند المطلوب إعادة طباعته غير صالح.");

        var actor = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == request.ActorUserId, ct)
            ?? throw new InvalidOperationException("المستخدم غير موجود.");
        await ReprintAuthorization.AuthorizeAsync(_db, _approvalRegistry, actor, request.ManagerApprovalId, request.ManagerApproverUserId, request.Reason, ct);

        var label = kind == PrintDocumentKind.ShiftHandover ? PrintRules.ShiftHandoverLabel : PrintRules.ShiftCloseLabel;
        var exists = await _db.Shifts.AsNoTracking().AnyAsync(s => s.Id == request.DocumentId && s.ClosedAtUtc != null, ct);
        if (!exists) throw new InvalidOperationException("المستند المطلوب إعادة طباعته غير موجود.");

        var now = DateTimeOffset.UtcNow;
        // The short paper always exists already (the close printed it), so asking again is a reprint. The full statement is
        // printed by nobody at the close: the first request is the paper itself, only a later one is a copy of it.
        var alreadyPrinted = kind == PrintDocumentKind.ShiftHandover
            || await _db.PrintJobs.AsNoTracking().AnyAsync(j => j.OrderId == request.DocumentId && j.DocumentKind == nameof(PrintDocumentKind.ShiftClose), ct);
        var job = DocumentPrintJobs.Build(kind, request.DocumentId, label, actor.Name, now, reprintRequestId: request.RequestId, markAsReprint: alreadyPrinted);

        try
        {
            _db.PrintJobs.Add(job);
            _auditLog.Append(new AuditEvent(
                $"audit-{Guid.NewGuid():N}", actor.Id, actor.Name, actor.Role,
                alreadyPrinted ? $"إعادة طباعة {label}" : $"طباعة {label}", "shift",
                $"{(alreadyPrinted ? "إعادة طباعة" : "طباعة")} {label} ({request.DocumentId})"
                    + (string.IsNullOrWhiteSpace(request.Reason) ? "" : $" - السبب: {request.Reason.Trim()}"),
                "normal", now, ReferenceId: request.DocumentId, Reason: request.Reason));
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            var replay = await _db.PrintJobs.AsNoTracking().Where(j => j.CreateRequestId == request.RequestId).ToListAsync(ct);
            if (replay.Count > 0)
                return new CreatePrintJobsResult(replay.Select(CreatePrintJobsHandler.ToDto).ToList(), WasReplayed: true);
            throw new PrintingConflictException("تعذر إنشاء أمر إعادة الطباعة بسبب تعارض في مفتاح منع التكرار - يحتاج مراجعة يدوية.");
        }

        return new CreatePrintJobsResult(new[] { CreatePrintJobsHandler.ToDto(job) }, WasReplayed: false);
    }
}
