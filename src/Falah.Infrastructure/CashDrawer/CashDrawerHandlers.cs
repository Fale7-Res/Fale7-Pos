namespace Falah.Infrastructure.CashDrawer;

using Falah.Application.CashDrawer;
using Falah.Domain.Audit;
using Falah.Domain.Authorization;
using Falah.Domain.Common;
using Falah.Domain.Financial;
using Falah.Domain.Shifts;
using Falah.Infrastructure.Orders;
using Falah.Infrastructure.Persistence;
using Falah.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

/// <summary>Ported from addCashMovement's 'drawer_open' case - gated on `cash_drawer` (permission OR
/// a matching approval, matching the reference app's own authorizeCommand call), requires an open
/// shift exactly like the reference app's own `if (!activeShift) throw`. Never touches Treasury -
/// see CashDrawerOpenEntity's own doc comment for why this must never depend on, or be depended on
/// by, financial truth.</summary>
public sealed class OpenCashDrawerHandler
{
    private readonly FalahDbContext _db;
    private readonly IApprovalRegistry _approvalRegistry;
    private readonly IAuditLog _auditLog;

    public OpenCashDrawerHandler(FalahDbContext db, IApprovalRegistry approvalRegistry, IAuditLog auditLog)
    {
        _db = db;
        _approvalRegistry = approvalRegistry;
        _auditLog = auditLog;
    }

    public async Task<CashDrawerOpenDto> HandleAsync(OpenCashDrawerRequest request, CancellationToken ct = default)
    {
        var id = $"cash-drawer-{request.RequestId}";
        var existing = await _db.CashDrawerOpens.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct);
        if (existing is not null) return ToDto(existing);

        if (string.IsNullOrWhiteSpace(request.Reason)) throw new DomainException("سبب فتح الدرج مطلوب.");

        var actorUser = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == request.ActorUserId, ct)
            ?? throw new InvalidOperationException("المستخدم غير موجود.");
        var actor = OrderMapper.ToActor(actorUser);

        var shift = await _db.Shifts.AsNoTracking().FirstOrDefaultAsync(s => s.Id == request.ShiftId, ct)
            ?? throw new InvalidOperationException("الوردية غير موجودة.");
        if (shift.Status != nameof(ShiftStatus.Open)) throw new DomainException("يجب فتح وردية قبل فتح درج النقدية.");

        ManagerApproval? approval = null;
        if (!string.IsNullOrEmpty(request.ManagerApprovalId))
        {
            var approverUser = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == request.ManagerApproverUserId, ct)
                ?? throw new DomainException("المعتمد غير موجود.");
            approval = new ManagerApproval(request.ManagerApprovalId, approverUser.Id, approverUser.Name,
                approverUser.Role, DateTimeOffset.UtcNow, "cash_drawer", request.Reason);
        }
        var authorization = AuthorizationPolicy.AuthorizeCommand(_approvalRegistry, actor, "cash_drawer", approval, requireApproval: true);

        var entity = new CashDrawerOpenEntity
        {
            Id = id, ShiftId = shift.Id, Reason = request.Reason.Trim(), RequestedBy = actorUser.Name,
            ApprovedBy = authorization.Approver?.ApproverName, Status = nameof(CashDrawerCommandStatus.Requested),
            RequestedAtUtc = DateTimeOffset.UtcNow,
        };
        try
        {
            _db.CashDrawerOpens.Add(entity);
            // Severity 'warning', matching the reference app's own choice for this exact action -
            // a drawer open with no attached sale is worth a manager's later glance, not a routine
            // 'normal' event, but nowhere near 'critical' either (no money has moved).
            _auditLog.Append(new AuditEvent(
                $"audit-{Guid.NewGuid():N}", actorUser.Id, actorUser.Name, actorUser.Role,
                "فتح درج النقدية", "cash", request.Reason.Trim(), "warning", entity.RequestedAtUtc,
                ShiftId: entity.ShiftId, AuthorizedBy: entity.ApprovedBy, ReferenceId: entity.Id));
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            var replay = await _db.CashDrawerOpens.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct);
            if (replay is null) throw;
            return ToDto(replay);
        }
        return ToDto(entity);
    }

    internal static CashDrawerOpenDto ToDto(CashDrawerOpenEntity e) =>
        new(e.Id, e.ShiftId, e.Reason, e.RequestedBy, e.ApprovedBy, e.Status, e.LastError, e.RequestedAtUtc);
}

/// <summary>
/// Owner, 2026-12-11: «كمان لوحده مع كل أوردر كاش يتدفع على الكاشير، وكل مره ولو كان زحمه ومفتوح ولسه بيضرب اوردرات». Money taken
/// in cash at the till - a sale or a pickup's collection, alone or as part of a split - queues a drawer opening in the same save
/// as the sale, every time (a pulse to a drawer already open does nothing). No reason, no manager and no audit line of its
/// own: the sale is the record. Its id comes from the sale's request id, so a replayed sale - which returns before reaching
/// here - can never queue a second one. Sent only by a print station with CashDrawerKickEnabled, and only within
/// CashDrawer:KickMaxAgeSeconds, exactly like a pulse asked for by hand.
/// </summary>
public static class CashSaleDrawer
{
    public static bool TakesCash(PaymentMethod method, IEnumerable<PaymentSplit>? splits, Money payable) =>
        payable.IsPositive && (method == PaymentMethod.Cash
            || (method == PaymentMethod.Multi && splits is not null && splits.Any(s => s.Method == PaymentMethod.Cash && s.Amount.IsPositive)));

    public static void Queue(FalahDbContext db, string id, string shiftId, string reason, string cashierName, DateTimeOffset now) =>
        db.CashDrawerOpens.Add(new CashDrawerOpenEntity
        {
            Id = id, ShiftId = shiftId, Reason = reason, RequestedBy = cashierName,
            Status = nameof(CashDrawerCommandStatus.Requested), RequestedAtUtc = now,
        });
}

/// <summary>Physical verification deferred until real hardware testing - see
/// CashDrawerOpenEntity's own doc comment. Mirrors ReportPrintJobResultHandler's shape: idempotent,
/// never touches anything beyond this one command's own status.</summary>
public sealed class ReportCashDrawerResultHandler
{
    private readonly FalahDbContext _db;
    public ReportCashDrawerResultHandler(FalahDbContext db) => _db = db;

    public async Task<CashDrawerOpenDto> HandleAsync(ReportCashDrawerResultRequest request, CancellationToken ct = default)
    {
        var entity = await _db.CashDrawerOpens.FirstOrDefaultAsync(c => c.Id == request.CashDrawerOpenId, ct)
            ?? throw new InvalidOperationException("طلب فتح الدرج غير موجود.");
        _ = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == request.ReportedByUserId, ct)
            ?? throw new InvalidOperationException("المستخدم غير موجود.");

        // An expired command was never sent; a late report cannot make it look like it was.
        if (entity.Status == nameof(CashDrawerCommandStatus.Expired)) return OpenCashDrawerHandler.ToDto(entity);

        entity.Status = request.Succeeded ? nameof(CashDrawerCommandStatus.Succeeded) : nameof(CashDrawerCommandStatus.Failed);
        entity.LastError = request.Succeeded ? null : request.Error;
        entity.ReportedAtUtc = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);

        return OpenCashDrawerHandler.ToDto(entity);
    }
}

/// <summary>
/// HW1. The open-drawer commands the print station wired to the till's drawer sends to its printer.
///
/// A receipt printer opens a cash drawer when it receives a pulse command on its drawer port; the
/// print agent on that station claims the commands and sends the pulse. Claimed atomically (one
/// station, once - same locking as print-job claims). A command not claimed within
/// <c>CashDrawer:KickMaxAgeSeconds</c> is expired and never sent: a drawer springing open minutes
/// after somebody asked - because the station was off, or the network was down - is worse than one
/// that did not open, and the cashier can simply ask again.
/// </summary>
public sealed class CashDrawerKickQueue
{
    private readonly FalahDbContext _db;
    public CashDrawerKickQueue(FalahDbContext db) => _db = db;

    public async Task<List<CashDrawerOpenDto>> ClaimAsync(string agentId, string agentUserName, TimeSpan maxAge, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var cutoff = now - maxAge;
        await _db.Database.ExecuteSqlRawAsync(
            """
            UPDATE CashDrawerOpens SET Status = {0}, LastError = {1}, ReportedAtUtc = {2}
            WHERE Status = {3} AND RequestedAtUtc < {4}
            """,
            new object[]
            {
                nameof(CashDrawerCommandStatus.Expired),
                "لم يُرسل أمر فتح الدرج لأنه تأخر عن موعده (لم يكن جهاز الطباعة متصلاً) - اطلب الفتح من جديد إذا لزم.",
                now, nameof(CashDrawerCommandStatus.Requested), cutoff,
            }, ct);

        var claimed = await _db.CashDrawerOpens.FromSqlRaw(
                """
                UPDATE CashDrawerOpens WITH (ROWLOCK, READPAST, UPDLOCK)
                SET Status = {0}
                OUTPUT INSERTED.*
                WHERE Status = {1} AND RequestedAtUtc >= {2}
                """,
                nameof(CashDrawerCommandStatus.Dispatched), nameof(CashDrawerCommandStatus.Requested), cutoff)
            .AsNoTracking()
            .ToListAsync(ct);

        foreach (var command in claimed)
        {
            _db.ControlAuditEvents.Add(new ControlAuditEventEntity
            {
                Id = $"audit-{Guid.NewGuid():N}", Action = "cash_drawer_dispatched", Actor = agentUserName, EntityId = command.Id,
                Reason = $"أُرسل أمر فتح الدرج إلى جهاز الطباعة {agentId}", CreatedAtUtc = now,
            });
        }
        if (claimed.Count > 0) await _db.SaveChangesAsync(ct);

        return claimed.OrderBy(c => c.RequestedAtUtc).Select(OpenCashDrawerHandler.ToDto).ToList();
    }
}
