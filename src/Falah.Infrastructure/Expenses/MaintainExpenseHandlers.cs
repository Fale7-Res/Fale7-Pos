namespace Falah.Infrastructure.Expenses;

using System.Data;
using System.Text.Json;
using Falah.Application.Expenses;
using Falah.Domain.Audit;
using Falah.Domain.Authorization;
using Falah.Domain.Common;
using Falah.Domain.Financial;
using Falah.Domain.Printing;
using Falah.Domain.Shifts;
using Falah.Infrastructure.BusinessDay;
using Falah.Infrastructure.Orders;
using Falah.Infrastructure.Persistence;
using Falah.Infrastructure.Persistence.Entities;
using Falah.Infrastructure.Treasury;
using Microsoft.EntityFrameworkCore;

/// <summary>Manager-permission corrections to a drawer expense. Only the still-open shift is mutable;
/// the expense and its linked treasury movement are changed together and the prior values remain in audit.</summary>
public sealed class EditExpenseHandler
{
    private readonly FalahDbContext _db;
    private readonly IAuditLog _auditLog;

    public EditExpenseHandler(FalahDbContext db, IAuditLog auditLog) { _db = db; _auditLog = auditLog; }

    public static string AuditId(string requestId) => $"audit-expense-edit-{requestId}";

    public async Task<EditExpenseResult> HandleAsync(EditExpenseRequest request, CancellationToken ct = default)
    {
        InputRules.AssertRequestId(request.RequestId);
        // Replay first, before any validation or permission check (a retried request that already applied must answer with its
        // saved result even if the permission or a category has changed since).
        if (await ReplayAsync(request.RequestId, request.ExpenseId, ct) is { } earlyReplay) return earlyReplay;
        if (string.IsNullOrWhiteSpace(request.Reason)) throw new DomainException("سبب تعديل المصروف مطلوب.");
        var normalizedDescription = request.Description?.Trim();
        if (string.IsNullOrWhiteSpace(normalizedDescription)) throw new DomainException("بيان المصروف مطلوب.");
        InputRules.AssertMaxLength(request.Reason.Trim(), InputRules.MaxReasonLength, "سبب التعديل");
        InputRules.AssertMaxLength(normalizedDescription, InputRules.MaxDescriptionLength, "بيان المصروف");
        if (request.AmountPiastres <= 0) throw new DomainException("مبلغ المصروف يجب أن يكون أكبر من صفر.");
        ExpenseCategories.AssertAllowed(request.Category);

        var actorEntity = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == request.ActorUserId, ct)
            ?? throw new InvalidOperationException("المستخدم غير موجود.");
        var actor = OrderMapper.ToActor(actorEntity);
        if (!AuthorizationPolicy.HasPermission(actor, "expenses_edit"))
            throw new DomainException("تعديل المصروف يحتاج صلاحية تعديل المصروفات.");

        await using var transaction = await _db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        try
        {
            await FinancialAdmission.AcquireAsync(_db, ct);
            if (await ReplayAsync(request.RequestId, request.ExpenseId, ct) is { } admissionReplay) return admissionReplay;

            var expense = await _db.Expenses.FromSqlRaw(
                "SELECT * FROM Expenses WITH (UPDLOCK, ROWLOCK, HOLDLOCK) WHERE Id = {0}", request.ExpenseId)
                .FirstOrDefaultAsync(ct) ?? throw new InvalidOperationException("المصروف غير موجود.");
            EnsureOpenDrawerExpense(expense);
            var shift = await _db.Shifts.AsNoTracking().FirstOrDefaultAsync(s => s.Id == expense.ShiftId, ct);
            if (shift?.Status != nameof(ShiftStatus.Open))
                throw new DomainException("لا يمكن تعديل مصروف بعد إغلاق ورديته.");
            var openDayId = await BusinessDayGate.RequireOpenAsync(_db, ct);
            if (expense.BusinessDayId is not null && expense.BusinessDayId != openDayId)
                throw new DomainException("لا يمكن تعديل مصروف من يوم عمل آخر.");
            if (await _db.Expenses.AsNoTracking().AnyAsync(e => e.Id == ReverseExpenseHandler.ReversalIdFor(expense.Id), ct))
                throw new DomainException("تم تصحيح هذا المصروف بالفعل؛ لا يمكن تعديله مرة أخرى.");

            var movement = expense.TreasuryMovementId is null ? null
                : await _db.TreasuryMovements.FromSqlRaw(
                    "SELECT * FROM TreasuryMovements WITH (UPDLOCK, ROWLOCK, HOLDLOCK) WHERE Id = {0}", expense.TreasuryMovementId)
                    .FirstOrDefaultAsync(ct);
            if (movement is null || movement.Type != "expense_payment" || movement.Status != nameof(MovementStatus.Posted)
                || movement.AmountPiastres != expense.AmountPiastres || movement.ShiftId != expense.ShiftId
                || movement.SourceAccountId != expense.PaymentAccountId || movement.DestinationAccountId is not null
                || movement.ReferenceType != "expense" || movement.ReferenceId != expense.Id)
                throw new DomainException("حركة الخزنة المرتبطة بالمصروف غير مكتملة؛ يحتاج السجل مراجعة المدير.");

            var old = ToDto(expense);
            if (request.AmountPiastres > expense.AmountPiastres)
            {
                var extra = Money.FromPiastres(request.AmountPiastres - expense.AmountPiastres);
                var balances = await TreasuryBalanceQuery.LockAndReadBalanceAsync(_db, expense.PaymentAccountId, ct);
                FinancialRules.AssertProtectedSourceBalance(balances, expense.PaymentAccountId, extra);
            }

            var journalKey = $"expense-edit-{request.RequestId}";
            var journal = new EfFinancialJournal(_db);
            if (!journal.TryStart(journalKey, "expense_edit"))
                throw new ExpenseConflictException("مفتاح تعديل المصروف مستخدم بالفعل.");

            var now = DateTimeOffset.UtcNow;
            var normalizedCategory = request.Category?.Trim();
            if (string.IsNullOrWhiteSpace(normalizedCategory)) throw new DomainException("فئة المصروف مطلوبة.");
            expense.Category = normalizedCategory;
            expense.AmountPiastres = request.AmountPiastres;
            expense.Description = normalizedDescription;
            movement.AmountPiastres = request.AmountPiastres;
            movement.Reason = normalizedDescription;
            var updated = ToDto(expense);

            _auditLog.Append(new AuditEvent(
                AuditId(request.RequestId), actorEntity.Id, actorEntity.Name, actorEntity.Role,
                "تعديل مصروف", "cash", $"تعديل مصروف {expense.Id}: {request.Reason.Trim()}", "critical", now,
                ShiftId: expense.ShiftId, Reason: request.Reason.Trim(), AuthorizedBy: actorEntity.Name,
                PreviousValue: JsonSerializer.Serialize(old), NewValue: JsonSerializer.Serialize(updated),
                OperationId: request.RequestId, ReferenceId: expense.Id));

            journal.Complete(journalKey);
            await _db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return new EditExpenseResult(updated, false);
        }
        catch (Exception ex) when (ex is DbUpdateException or ExpenseConflictException || BalanceLockContention.IsContention(ex))
        {
            await transaction.RollbackAsync(ct);
            if (await ReplayAsync(request.RequestId, request.ExpenseId, ct) is { } replayAfterConflict) return replayAfterConflict;
            if (BalanceLockContention.IsContention(ex)) throw new ExpenseConflictException(BalanceLockContention.RetryMessage);
            throw new ExpenseConflictException("تعذر تعديل المصروف بسبب تعارض؛ أعد المحاولة بنفس رقم العملية.");
        }
    }

    private async Task<EditExpenseResult?> ReplayAsync(string requestId, string expenseId, CancellationToken ct)
    {
        var audit = await _db.AuditEvents.AsNoTracking().FirstOrDefaultAsync(e => e.Id == AuditId(requestId), ct);
        if (audit is null) return null;
        if (audit.ReferenceId != expenseId) throw new DomainException("رقم العملية مستخدم لتعديل مصروف آخر.");
        if (audit.NewValue is not { } json) throw new DomainException("نتيجة تعديل المصروف المحفوظة غير مكتملة؛ يحتاج السجل مراجعة.");
        var dto = JsonSerializer.Deserialize<ExpenseDto>(json) ?? throw new DomainException("نتيجة تعديل المصروف غير صالحة.");
        return new EditExpenseResult(dto, true);
    }

    internal static ExpenseDto ToDto(ExpenseEntity e) => new(
        e.Id, e.Category, e.AmountPiastres, e.Description, e.ShiftId, e.PaidFromDrawer,
        e.PaymentAccountId, e.CreatedByUserId, e.BusinessDate.ToString("yyyy-MM-dd"), e.CreatedAtUtc);

    internal static void EnsureOpenDrawerExpense(ExpenseEntity expense)
    {
        if (!expense.PaidFromDrawer || expense.PaymentAccountId != TreasuryAccounts.Drawer)
            throw new DomainException("تعديل وإزالة هذه الشاشة متاحان لمصروفات درج الوردية فقط.");
        if (expense.AmountPiastres <= 0 || expense.Id.StartsWith("exp-rev-", StringComparison.Ordinal))
            throw new DomainException("لا يمكن تعديل قيد تصحيح المصروف.");
    }
}

/// <summary>Permanent removal is restricted to an open drawer shift and to money the manager confirms
/// never left, or that has a full recorded return. Audit events and journal entries remain.</summary>
public sealed class DeleteExpenseHandler
{
    private readonly FalahDbContext _db;
    private readonly IAuditLog _auditLog;

    public DeleteExpenseHandler(FalahDbContext db, IAuditLog auditLog) { _db = db; _auditLog = auditLog; }

    public static string AuditId(string requestId) => $"audit-expense-delete-{requestId}";

    public async Task<DeleteExpenseResult> HandleAsync(DeleteExpenseRequest request, CancellationToken ct = default)
    {
        InputRules.AssertRequestId(request.RequestId);
        if (await ReplayAsync(request.RequestId, request.ExpenseId, ct) is { } earlyReplay) return earlyReplay;   // replay first, before any validation
        if (string.IsNullOrWhiteSpace(request.Reason)) throw new DomainException("سبب حذف المصروف مطلوب.");
        InputRules.AssertMaxLength(request.Reason.Trim(), InputRules.MaxReasonLength, "سبب الحذف");
        var dispositionType = ExpenseCorrectionRules.MovementTypeFor(request.CashDisposition);

        var actorEntity = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == request.ActorUserId, ct)
            ?? throw new InvalidOperationException("المستخدم غير موجود.");
        var actor = OrderMapper.ToActor(actorEntity);
        if (!AuthorizationPolicy.HasPermission(actor, "expenses_delete"))
            throw new DomainException("حذف المصروف يحتاج صلاحية حذف المصروفات.");

        await using var transaction = await _db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        try
        {
            await FinancialAdmission.AcquireAsync(_db, ct);
            if (await ReplayAsync(request.RequestId, request.ExpenseId, ct) is { } admissionReplay) return admissionReplay;

            var expense = await _db.Expenses.FromSqlRaw(
                "SELECT * FROM Expenses WITH (UPDLOCK, ROWLOCK, HOLDLOCK) WHERE Id = {0}", request.ExpenseId)
                .FirstOrDefaultAsync(ct) ?? throw new InvalidOperationException("المصروف غير موجود.");
            EditExpenseHandler.EnsureOpenDrawerExpense(expense);
            var shift = await _db.Shifts.AsNoTracking().FirstOrDefaultAsync(s => s.Id == expense.ShiftId, ct);
            if (shift?.Status != nameof(ShiftStatus.Open))
                throw new DomainException("لا يمكن حذف مصروف بعد إغلاق ورديته.");
            var openDayId = await BusinessDayGate.RequireOpenAsync(_db, ct);
            if (expense.BusinessDayId is not null && expense.BusinessDayId != openDayId)
                throw new DomainException("لا يمكن حذف مصروف من يوم عمل آخر.");

            var originalMovement = expense.TreasuryMovementId is null ? null
                : await _db.TreasuryMovements.FromSqlRaw(
                    "SELECT * FROM TreasuryMovements WITH (UPDLOCK, ROWLOCK, HOLDLOCK) WHERE Id = {0}", expense.TreasuryMovementId)
                    .FirstOrDefaultAsync(ct);
            if (originalMovement is null || originalMovement.Type != "expense_payment"
                || originalMovement.Status != nameof(MovementStatus.Posted) || originalMovement.AmountPiastres != expense.AmountPiastres
                || originalMovement.ShiftId != expense.ShiftId || originalMovement.SourceAccountId != expense.PaymentAccountId
                || originalMovement.DestinationAccountId is not null || originalMovement.ReferenceType != "expense"
                || originalMovement.ReferenceId != expense.Id)
                throw new DomainException("حركة الخزنة المرتبطة بالمصروف غير مكتملة؛ يحتاج السجل مراجعة المدير.");

            var reversal = await _db.Expenses.FromSqlRaw(
                "SELECT * FROM Expenses WITH (UPDLOCK, ROWLOCK, HOLDLOCK) WHERE Id = {0}", ReverseExpenseHandler.ReversalIdFor(expense.Id))
                .FirstOrDefaultAsync(ct);
            TreasuryMovementEntity? reversalMovement = null;
            if (reversal is not null)
            {
                if (reversal.AmountPiastres != -expense.AmountPiastres || reversal.TreasuryMovementId is null)
                    throw new DomainException("لا يمكن الحذف بعد تصحيح جزئي للمصروف؛ يجب تسوية التصحيح أولًا.");
                reversalMovement = await _db.TreasuryMovements.FromSqlRaw(
                    "SELECT * FROM TreasuryMovements WITH (UPDLOCK, ROWLOCK, HOLDLOCK) WHERE Id = {0}", reversal.TreasuryMovementId)
                    .FirstOrDefaultAsync(ct);
                if (reversalMovement is null || reversalMovement.Status != nameof(MovementStatus.Posted)
                    || reversalMovement.AmountPiastres != expense.AmountPiastres
                    || reversalMovement.DestinationAccountId != expense.PaymentAccountId
                    || reversalMovement.SourceAccountId is not null || reversalMovement.ShiftId != expense.ShiftId
                    || reversalMovement.Type != dispositionType || reversalMovement.ReferenceType != "expense"
                    || reversalMovement.ReferenceId != expense.Id)
                    throw new DomainException("حركة عودة المبلغ لا تطابق المصروف؛ يحتاج السجل مراجعة المدير.");
            }
            else if (request.CashDisposition != ExpenseCorrectionRules.NotPaid)
            {
                throw new DomainException("لا يوجد قيد موثق لعودة كامل المبلغ. سجّل عودته من شاشة التقرير قبل الحذف.");
            }

            if (await _db.PrintJobs.AsNoTracking().AnyAsync(j => j.OrderId == expense.Id
                    && (j.Status == nameof(PrintJobStatus.Pending) || j.Status == nameof(PrintJobStatus.Sending)), ct))
                throw new DomainException("للمصروف ورقة طباعة معلقة؛ أنهِ الطباعة أو ألغها قبل الحذف.");

            var journalKey = $"expense-delete-{request.RequestId}";
            var journal = new EfFinancialJournal(_db);
            if (!journal.TryStart(journalKey, "expense_delete"))
                throw new ExpenseConflictException("مفتاح حذف المصروف مستخدم بالفعل.");

            var old = EditExpenseHandler.ToDto(expense);
            var now = DateTimeOffset.UtcNow;
            var result = new DeleteExpenseResult(expense.Id, expense.AmountPiastres, expense.PaymentAccountId, request.CashDisposition, false);
            _auditLog.Append(new AuditEvent(
                AuditId(request.RequestId), actorEntity.Id, actorEntity.Name, actorEntity.Role,
                "حذف مصروف نهائيًا", "cash",
                $"حذف مصروف {expense.Id} ({expense.Category}) بعد تأكيد {request.CashDisposition}: {request.Reason.Trim()}",
                "critical", now, ShiftId: expense.ShiftId, Reason: request.Reason.Trim(), AuthorizedBy: actorEntity.Name,
                PreviousValue: JsonSerializer.Serialize(old), NewValue: JsonSerializer.Serialize(result),
                OperationId: request.RequestId, ReferenceId: expense.Id));

            _db.TreasuryMovements.Remove(originalMovement);
            if (reversalMovement is not null) _db.TreasuryMovements.Remove(reversalMovement);
            if (reversal is not null) _db.Expenses.Remove(reversal);
            _db.Expenses.Remove(expense);
            journal.Complete(journalKey);
            await _db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return result;
        }
        catch (Exception ex) when (ex is DbUpdateException or ExpenseConflictException || BalanceLockContention.IsContention(ex))
        {
            await transaction.RollbackAsync(ct);
            if (await ReplayAsync(request.RequestId, request.ExpenseId, ct) is { } replayAfterConflict) return replayAfterConflict;
            if (BalanceLockContention.IsContention(ex)) throw new ExpenseConflictException(BalanceLockContention.RetryMessage);
            throw new ExpenseConflictException("تعذر حذف المصروف بسبب تعارض؛ أعد المحاولة بنفس رقم العملية.");
        }
    }

    private async Task<DeleteExpenseResult?> ReplayAsync(string requestId, string expenseId, CancellationToken ct)
    {
        var audit = await _db.AuditEvents.AsNoTracking().FirstOrDefaultAsync(e => e.Id == AuditId(requestId), ct);
        if (audit is null) return null;
        if (audit.ReferenceId != expenseId) throw new DomainException("رقم العملية مستخدم لحذف مصروف آخر.");
        if (audit.NewValue is not { } json) throw new DomainException("نتيجة حذف المصروف المحفوظة غير مكتملة؛ يحتاج السجل مراجعة.");
        var result = JsonSerializer.Deserialize<DeleteExpenseResult>(json) ?? throw new DomainException("نتيجة حذف المصروف غير صالحة.");
        return result with { WasReplayed = true };
    }
}
