namespace Falah.Infrastructure.Printing;

using Falah.Application.Printing;
using Falah.Domain.Audit;
using Falah.Domain.Common;
using Falah.Domain.Orders;
using Falah.Domain.Printing;
using Falah.Infrastructure.Orders;
using Falah.Infrastructure.Persistence;
using Falah.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Creates one PrintJob per ticket an order needs: at most one customer-facing job (Receipt or
/// CallCenter, whichever the calling station explicitly asked for) plus one job per kitchen station
/// the order's own items actually touch (never requested - always derived from
/// PrintRules.DetermineKitchenRoutes, reading each item's own FROZEN OrderItem.PreparationStation -
/// the station that was authoritative at sale time, never the product's current live configuration,
/// so a later menu change can never alter how an already-committed order routes or reprints). Reads
/// the order but never writes to it, never touches Payment/Inventory/Treasury - printing is completely
/// decoupled from financial truth by construction, not by convention. Idempotent: job ids are
/// deterministic from (RequestId, Route), so retrying the exact same request cannot create a second
/// set of tickets for the same submission; a genuine reprint mints a NEW RequestId and is marked
/// IsReprint, producing a fresh, independent set of jobs without touching the order at all.
/// </summary>
public sealed class CreatePrintJobsHandler
{
    private readonly FalahDbContext _db;
    private readonly IAuditLog _auditLog;
    private readonly Falah.Domain.Authorization.IApprovalRegistry _approvalRegistry;
    public CreatePrintJobsHandler(FalahDbContext db, IAuditLog auditLog, Falah.Domain.Authorization.IApprovalRegistry approvalRegistry)
    { _db = db; _auditLog = auditLog; _approvalRegistry = approvalRegistry; }

    public async Task<CreatePrintJobsResult> HandleAsync(CreatePrintJobsRequest request, CancellationToken ct = default)
    {
        var existing = await _db.PrintJobs.AsNoTracking()
            .Where(j => j.CreateRequestId == request.RequestId).ToListAsync(ct);
        if (request.IsReprint && existing.Count > 0) return new CreatePrintJobsResult(existing.Select(ToDto).ToList(), WasReplayed: true);

        PrintRoute? customerRoute = null;
        if (!string.IsNullOrEmpty(request.CustomerRoute))
        {
            // Owner, 2026-12-02: the driver's paper (DriverDispatch) can be printed again, as a reprint only - the first one comes from
            // assigning the driver.
            if (!Enum.TryParse<PrintRoute>(request.CustomerRoute, out var parsed)
                || parsed is not (PrintRoute.Receipt or PrintRoute.CallCenter or PrintRoute.DriverDispatch)
                || (parsed == PrintRoute.DriverDispatch && !request.IsReprint))
                throw new DomainException("مسار الطباعة المطلوب للعميل غير صالح.");
            customerRoute = parsed;
        }

        await using var transaction = await _db.Database.BeginTransactionAsync(ct);
        var order = await _db.Orders
            .FromSqlRaw("SELECT * FROM Orders WITH (UPDLOCK, HOLDLOCK) WHERE Id = {0}", request.OrderId)
            .AsNoTracking().Include(o => o.Items).FirstOrDefaultAsync(ct)
            ?? throw new InvalidOperationException("الطلب غير موجود.");
        var actorUser = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == request.ActorUserId, ct)
            ?? throw new InvalidOperationException("المستخدم غير موجود.");
        if (request.IsReprint)
            await ReprintAuthorization.AuthorizeAsync(_db, _approvalRegistry, actorUser, request.ManagerApprovalId, request.ManagerApproverUserId, request.Reason, ct);

        if (customerRoute == PrintRoute.DriverDispatch
            && !await _db.Deliveries.AsNoTracking().AnyAsync(d => d.OrderId == order.Id && d.DriverId != null, ct))
            throw new DomainException("الطلب ده مفيهوش سائق مسند. أسند سائق الأول وبعدين اطبع ورقته.");

        IReadOnlyCollection<PrintRoute> kitchenRoutes = request.IncludeKitchenRoutes
            ? PrintRules.DetermineKitchenRoutes(order.Items.Select(i => i.PreparationStation))
            : Array.Empty<PrintRoute>();

        var routes = new List<PrintRoute>(kitchenRoutes);
        if (customerRoute is { } cr) routes.Insert(0, cr);
        if (routes.Count == 0) throw new DomainException("لا توجد محطة طباعة مطلوبة لهذا الطلب.");

        var routeNames = routes.Select(r => r.ToString()).ToList();
        var firstJobs = request.IsReprint ? new List<PrintJobEntity>() : await _db.PrintJobs.AsNoTracking()
            .Where(j => j.OrderId == order.Id && !j.IsReprint && routeNames.Contains(j.Route)
                && j.DocumentKind != nameof(PrintDocumentKind.PickupReceipt) && j.DocumentKind != nameof(PrintDocumentKind.OrderAmendment)).ToListAsync(ct);
        var missingRoutes = routes.Where(r => !firstJobs.Any(j => j.Route == r.ToString()));
        var now = DateTimeOffset.UtcNow;
        var jobs = missingRoutes.Select(route => new PrintJobEntity
        {
            Id = $"printjob-{request.RequestId}-{route}", CreateRequestId = request.RequestId, OrderId = order.Id, OrderNumber = order.OrderNumber,
            Route = route.ToString(), Status = nameof(PrintJobStatus.Pending), AttemptCount = 0,
            IsReprint = request.IsReprint, CreatedBy = actorUser.Name, CreatedAtUtc = now,
        }).ToList();

        try
        {
            _db.PrintJobs.AddRange(jobs);
            // Only a genuine REPRINT is audited here - a routine first print of a fresh order is
            // not a sensitive event (PrintJobEntity/PrintJobAttemptEntity already carry its own full
            // attempt history); reproducing an already-committed order's tickets later is the
            // noteworthy action worth surfacing in the general trail too.
            if (request.IsReprint)
            {
                _auditLog.Append(new AuditEvent(
                    $"audit-{Guid.NewGuid():N}", actorUser.Id, actorUser.Name, actorUser.Role,
                    "إعادة طباعة طلب", "order",
                    $"إعادة طباعة الطلب {order.OrderNumber} - المسارات: {string.Join(", ", routes)}"
                        + (string.IsNullOrWhiteSpace(request.Reason) ? "" : $" - السبب: {request.Reason.Trim()}"),
                    "normal", now, ReferenceId: order.Id, Reason: request.Reason));
            }
            await _db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        catch (DbUpdateException)
        {
            await transaction.RollbackAsync(ct);
            var replay = await _db.PrintJobs.AsNoTracking().Where(j => j.CreateRequestId == request.RequestId).ToListAsync(ct);
            if (replay.Count > 0) return new CreatePrintJobsResult(replay.Select(ToDto).ToList(), WasReplayed: true);
            throw new PrintingConflictException("تعذر إنشاء طلبات الطباعة بسبب تعارض في مفتاح منع التكرار - يحتاج مراجعة يدوية.");
        }

        return new CreatePrintJobsResult(firstJobs.Concat(jobs).OrderBy(j => routeNames.IndexOf(j.Route)).Select(ToDto).ToList(), WasReplayed: jobs.Count == 0);
    }

    internal static PrintJobDto ToDto(PrintJobEntity j) => new(
        j.Id, j.OrderId, j.OrderNumber, j.Route, j.Status, j.AttemptCount, j.LastAttemptAtUtc, j.LastError, j.IsReprint, j.CreatedAtUtc);
}
