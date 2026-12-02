namespace Falah.Infrastructure.Expenses;

using Falah.Application.Expenses;
using Falah.Domain.Common;
using Falah.Domain.Authorization;
using Falah.Infrastructure.Orders;
using Falah.Domain.Shifts;
using Falah.Infrastructure.Persistence;
using Falah.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

/// <summary>Ported from expensesVisibleToActor in the reference app's lib/expense-visibility.mjs.
/// A cashier sees only their OWN open shift's drawer-paid expenses. A holder of an expense edit/delete
/// permission may inspect an open shift's drawer-paid expenses for those actions; report/treasury
/// permissions retain the date-wide view. This is enforced here, server-side.</summary>
public sealed class ExpenseQueryService
{
    private readonly FalahDbContext _db;
    public ExpenseQueryService(FalahDbContext db) => _db = db;

    public async Task<IReadOnlyList<ExpenseDto>> GetVisibleExpensesAsync(
        string actorUserId, string? shiftId, string? businessDate, CancellationToken ct = default)
    {
        var actorUser = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == actorUserId, ct)
            ?? throw new InvalidOperationException("المستخدم غير موجود.");

        IQueryable<ExpenseEntity> query;
        var actor = OrderMapper.ToActor(actorUser);
        var canReadAll = AuthorizationPolicy.HasPermission(actor, "reports_view")
            || AuthorizationPolicy.HasPermission(actor, "expenses_main_treasury");
        // An explicit shift request always means that shift's own drawer list, including for a manager
        // who also has report permissions. The date-only route remains the management-wide view.
        if (!canReadAll || !string.IsNullOrEmpty(shiftId))
        {
            if (string.IsNullOrEmpty(shiftId)) throw new DomainException("لا بد من تحديد الوردية.");
            var shift = await _db.Shifts.AsNoTracking().FirstOrDefaultAsync(s => s.Id == shiftId, ct);
            var canManage = AuthorizationPolicy.HasPermission(actor, "expenses_edit")
                || AuthorizationPolicy.HasPermission(actor, "expenses_delete");
            if (shift is null || shift.Status != nameof(ShiftStatus.Open)
                || shift.OpenedByUserId != actorUserId && !canManage) return Array.Empty<ExpenseDto>();
            query = _db.Expenses.AsNoTracking().Where(e => e.ShiftId == shiftId && e.PaidFromDrawer);
        }
        else
        {
            if (string.IsNullOrEmpty(businessDate) || !DateOnly.TryParse(businessDate, out var date))
                throw new DomainException("لا بد من تحديد تاريخ يوم العمل.");
            query = _db.Expenses.AsNoTracking().Where(e => e.BusinessDate == date);
        }

        var rows = await query.OrderByDescending(e => e.CreatedAtUtc).ToListAsync(ct);
        return rows.Select(ToDto).ToList();
    }

    private static ExpenseDto ToDto(ExpenseEntity e) => new(
        e.Id, e.Category, e.AmountPiastres, e.Description, e.ShiftId, e.PaidFromDrawer,
        e.PaymentAccountId, e.CreatedByUserId, e.BusinessDate.ToString("yyyy-MM-dd"), e.CreatedAtUtc);
}
