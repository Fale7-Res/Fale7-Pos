using Falah.Client.CashierWinUI.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Falah.Application.Approvals;
using Falah.Application.Expenses;
using System.Collections.ObjectModel;

namespace Falah.Client.CashierWinUI.ViewModels;

/// <summary>
/// Drawer expense entry only - a routine cashier action (petty cash: supplies, transport, cleaning,
/// urgent purchases). Main-treasury expenses are owner/manager-only money with no approval-token
/// fallback at all (see AuthorizationPolicy.AuthorizeExpense) and belong in a future Management
/// screen, not here. If the logged-in cashier doesn't hold expenses_add_drawer directly, a manager
/// PIN is resolved and exchanged for an approval first - same shape as the shift-close discrepancy
/// flow in CashierViewModel.ShiftClose.cs.
/// </summary>
public partial class CashierViewModel
{
    [ObservableProperty] private bool _isExpenseListOpen;
    [ObservableProperty] private bool _isLoadingShiftExpenses;
    [ObservableProperty] private string? _shiftExpensesError;
    public ObservableCollection<ExpenseDto> ShiftExpenses { get; } = new();
    public bool HasNoShiftExpenses => !IsLoadingShiftExpenses && ShiftExpenses.Count == 0;
    public IReadOnlyList<string> ExpenseCategoryOptions => Falah.Domain.Financial.ExpenseCategories.All;
    public bool CanManageExpenseEdits => _session.HasPermission("expenses_edit");
    public bool CanManageExpenseDeletes => _session.HasPermission("expenses_delete");

    [ObservableProperty] private bool _isEditExpenseOpen;
    [ObservableProperty] private ExpenseDto? _editExpenseTarget;
    [ObservableProperty] private string _editExpenseCategory = "";
    [ObservableProperty] private string _editExpenseAmountText = "";
    [ObservableProperty] private string _editExpenseDescription = "";
    [ObservableProperty] private string _editExpenseReason = "";
    [ObservableProperty] private string? _editExpenseError;
    [ObservableProperty] private bool _isSubmittingExpenseEdit;

    [ObservableProperty] private bool _isDeleteExpenseOpen;
    [ObservableProperty] private ExpenseDto? _deleteExpenseTarget;
    [ObservableProperty] private string _deleteExpenseReason = "";
    [ObservableProperty] private string? _deleteExpenseDisposition;
    [ObservableProperty] private string? _deleteExpenseError;
    [ObservableProperty] private bool _isDeletingExpense;

    private EditExpenseRequest? _pendingExpenseEdit;
    private DeleteExpenseRequest? _pendingExpenseDelete;

    public bool HasPendingExpenseMutation => _pendingExpenseEdit is not null || _pendingExpenseDelete is not null;
    public string PendingExpenseMutationLabel => _pendingExpenseEdit is not null ? "تعديل مصروف" : "حذف مصروف نهائي";
    public bool CanChangeExpenseEdit => !IsSubmittingExpenseEdit && _pendingExpenseEdit is null;
    public bool IsDeleteExpenseNotPaid
    {
        get => DeleteExpenseDisposition == Falah.Domain.Financial.ExpenseCorrectionRules.NotPaid;
        set { if (value) DeleteExpenseDisposition = Falah.Domain.Financial.ExpenseCorrectionRules.NotPaid; }
    }
    public bool IsDeleteExpenseCashReturned
    {
        get => DeleteExpenseDisposition == Falah.Domain.Financial.ExpenseCorrectionRules.CashReturned;
        set { if (value) DeleteExpenseDisposition = Falah.Domain.Financial.ExpenseCorrectionRules.CashReturned; }
    }

    partial void OnIsLoadingShiftExpensesChanged(bool value) => OnPropertyChanged(nameof(HasNoShiftExpenses));
    partial void OnEditExpenseTargetChanged(ExpenseDto? value) => OnPropertyChanged(nameof(CanChangeExpenseEdit));
    partial void OnDeleteExpenseDispositionChanged(string? value)
    {
        OnPropertyChanged(nameof(IsDeleteExpenseNotPaid));
        OnPropertyChanged(nameof(IsDeleteExpenseCashReturned));
    }

    /// <summary>Set when the expense's own category is no longer one the server accepts.</summary>
    [ObservableProperty] private string? _editExpenseCategoryNote;

    [RelayCommand]
    private void OpenEditExpense(ExpenseDto? expense)
    {
        if (!CanManageExpenseEdits || expense is null || expense.AmountPiastres <= 0 || !CanEditOperation) return;
        EditExpenseTarget = expense;
        var known = Falah.Domain.Financial.ExpenseCategories.All.Contains(expense.Category);
        EditExpenseCategory = known ? expense.Category : "أخرى";
        // The server accepts only the current categories, so an old one is saved as «أخرى» - the dialog says so instead of doing it silently.
        EditExpenseCategoryNote = known ? null : $"تصنيف المصروف الأصلي «{expense.Category}» مش متاح دلوقتي. هيتسجّل «أخرى» لو ما اخترتش تصنيف تاني.";
        EditExpenseAmountText = CashInput.Format(expense.AmountPiastres);
        EditExpenseDescription = expense.Description;
        EditExpenseReason = "";
        EditExpenseError = null;
        IsEditExpenseOpen = true;
    }

    [RelayCommand]
    private void CloseEditExpense()
    {
        if (_pendingExpenseEdit is not null || IsSubmittingExpenseEdit) return;
        IsEditExpenseOpen = false;
        EditExpenseTarget = null;
    }

    [RelayCommand]
    private async Task SubmitExpenseEditAsync()
    {
        if (_pendingExpenseEdit is not null) { await CompleteExpenseEditAsync(_pendingExpenseEdit); return; }
        if (!CanManageExpenseEdits || EditExpenseTarget is not { } target || IsSubmittingExpenseEdit) return;
        if (!CashInput.TryParse(EditExpenseAmountText, out var amount) || amount <= 0)
        { EditExpenseError = "أدخل مبلغًا صحيحًا أكبر من صفر."; return; }
        if (string.IsNullOrWhiteSpace(EditExpenseDescription) || string.IsNullOrWhiteSpace(EditExpenseReason))
        { EditExpenseError = "اكتب بيان المصروف وسبب التعديل."; return; }

        var request = new EditExpenseRequest($"expense-edit-{Guid.NewGuid():N}", target.ExpenseId,
            EditExpenseCategory, amount, EditExpenseDescription.Trim(), EditExpenseReason.Trim(), _session.CurrentUser!.Id);
        await CompleteExpenseEditAsync(request);
    }

    private async Task CompleteExpenseEditAsync(EditExpenseRequest request)
    {
        IsSubmittingExpenseEdit = true;
        EditExpenseError = null;
        _pendingExpenseEdit = request;
        Remember(ExpenseEditOperation, request);
        OnPropertyChanged(nameof(HasPendingExpenseMutation));
        OnPropertyChanged(nameof(PendingExpenseMutationLabel));
        OnPropertyChanged(nameof(CanChangeExpenseEdit));
        try
        {
            var result = await _session.Api.EditExpenseAsync(request);
            if (!result.Success || result.Value is null)
            {
                EditExpenseError = result.OutcomeUnknown
                    ? "لم يصل تأكيد التعديل؛ أعد المحاولة بنفس الطلب للتحقق قبل الإغلاق."
                    : result.Error ?? "تعذر تعديل المصروف.";
                if (!result.OutcomeUnknown)
                {
                    _pendingExpenseEdit = null;
                    Remember(ExpenseEditOperation, null);
                }
                return;
            }
            _pendingExpenseEdit = null;
            Remember(ExpenseEditOperation, null);
            IsEditExpenseOpen = false;
            EditExpenseTarget = null;
            LastSaleNote = "تم تعديل المصروف وتحديث حركة الدرج والتقرير.";
            await ReloadShiftExpensesAsync();
        }
        finally
        {
            IsSubmittingExpenseEdit = false;
            OnPropertyChanged(nameof(HasPendingExpenseMutation));
            OnPropertyChanged(nameof(PendingExpenseMutationLabel));
            OnPropertyChanged(nameof(CanChangeExpenseEdit));
            RefreshOperationState();
        }
    }

    [RelayCommand]
    private void OpenDeleteExpense(ExpenseDto? expense)
    {
        if (!CanManageExpenseDeletes || expense is null || expense.AmountPiastres <= 0 || !CanEditOperation) return;
        DeleteExpenseTarget = expense;
        DeleteExpenseReason = "";
        DeleteExpenseDisposition = null;
        DeleteExpenseError = null;
        IsDeleteExpenseOpen = true;
    }

    [RelayCommand]
    private void CloseDeleteExpense()
    {
        if (_pendingExpenseDelete is not null || IsDeletingExpense) return;
        IsDeleteExpenseOpen = false;
        DeleteExpenseTarget = null;
    }

    [RelayCommand]
    private async Task SubmitExpenseDeleteAsync()
    {
        if (_pendingExpenseDelete is not null) { await CompleteExpenseDeleteAsync(_pendingExpenseDelete); return; }
        if (!CanManageExpenseDeletes || DeleteExpenseTarget is not { } target || IsDeletingExpense) return;
        if (string.IsNullOrWhiteSpace(DeleteExpenseReason)) { DeleteExpenseError = "اكتب سبب الحذف."; return; }
        if (DeleteExpenseDisposition is null) { DeleteExpenseError = "حدّد ما حدث للمبلغ قبل الحذف."; return; }
        var request = new DeleteExpenseRequest($"expense-delete-{Guid.NewGuid():N}", target.ExpenseId,
            DeleteExpenseReason.Trim(), DeleteExpenseDisposition, _session.CurrentUser!.Id);
        await CompleteExpenseDeleteAsync(request);
    }

    private async Task CompleteExpenseDeleteAsync(DeleteExpenseRequest request)
    {
        IsDeletingExpense = true;
        DeleteExpenseError = null;
        _pendingExpenseDelete = request;
        Remember(ExpenseDeleteOperation, request);
        OnPropertyChanged(nameof(HasPendingExpenseMutation));
        OnPropertyChanged(nameof(PendingExpenseMutationLabel));
        try
        {
            var result = await _session.Api.DeleteExpenseAsync(request);
            if (!result.Success || result.Value is null)
            {
                DeleteExpenseError = result.OutcomeUnknown
                    ? "لم يصل تأكيد الحذف؛ أعد المحاولة بنفس الطلب للتحقق قبل الإغلاق."
                    : result.Error ?? "تعذر حذف المصروف.";
                if (!result.OutcomeUnknown)
                {
                    _pendingExpenseDelete = null;
                    Remember(ExpenseDeleteOperation, null);
                }
                return;
            }
            _pendingExpenseDelete = null;
            Remember(ExpenseDeleteOperation, null);
            IsDeleteExpenseOpen = false;
            DeleteExpenseTarget = null;
            LastSaleNote = "تم حذف المصروف نهائيًا بعد تسجيل السبب، وتم تحديث التقرير والدرج.";
            await ReloadShiftExpensesAsync();
        }
        finally
        {
            IsDeletingExpense = false;
            OnPropertyChanged(nameof(HasPendingExpenseMutation));
            OnPropertyChanged(nameof(PendingExpenseMutationLabel));
            RefreshOperationState();
        }
    }

    [RelayCommand]
    private async Task RetryPendingExpenseMutationAsync()
    {
        if (_pendingExpenseEdit is { } edit) await CompleteExpenseEditAsync(edit);
        else if (_pendingExpenseDelete is { } delete) await CompleteExpenseDeleteAsync(delete);
    }

    [ObservableProperty] private bool _isAddExpenseOpen;
    [ObservableProperty] private string _expenseCategory = "مستلزمات تشغيل";
    [ObservableProperty] private string _expenseAmountText = "0";
    [ObservableProperty] private string _expenseDescription = "";
    [ObservableProperty] private string _expenseManagerPin = "";
    [ObservableProperty] private string? _expenseError;
    [ObservableProperty] private bool _isSubmittingExpense;

    public bool ExpenseNeedsApproval => !_session.HasPermission("expenses_add_drawer");

    [RelayCommand]
    private async Task OpenShiftExpensesAsync()
    {
        if (IsOperationBusy || _session.ShiftId is null || _session.CurrentUser is null) return;
        IsExpenseListOpen = true;
        IsLoadingShiftExpenses = true;
        ShiftExpensesError = null;
        try
        {
            await ReloadShiftExpensesAsync();
        }
        finally { IsLoadingShiftExpenses = false; }
    }

    private async Task ReloadShiftExpensesAsync()
    {
        if (_session.ShiftId is not { } shiftId || _session.CurrentUser is not { } user) return;
        try
        {
            var result = await _session.Api.GetShiftExpensesAsync(user.Id, shiftId);
            if (!result.Success || result.Value is null)
            {
                ShiftExpensesError = result.Error ?? "تعذر تحميل مصروفات الوردية.";
                return;
            }
            ShiftExpenses.Clear();
            foreach (var expense in result.Value) ShiftExpenses.Add(expense);
            OnPropertyChanged(nameof(HasNoShiftExpenses));
        }
        catch (Exception ex)
        {
            ShiftExpensesError = ex.Message;
        }
    }

    [RelayCommand]
    private void CloseShiftExpenses() { if (!HasPendingExpenseMutation) IsExpenseListOpen = false; }

    [RelayCommand]
    private void OpenAddExpense()
    {
        if (!CanEditOperation) return;
        ExpenseCategory = "مستلزمات تشغيل";
        ExpenseAmountText = "0";
        ExpenseDescription = "";
        ExpenseManagerPin = "";
        ExpenseError = null;
        IsAddExpenseOpen = true;
        OnPropertyChanged(nameof(ExpenseNeedsApproval));
    }

    [RelayCommand]
    private void SetExpenseCategory(string category) => ExpenseCategory = category;

    [RelayCommand]
    private void CancelAddExpense() { if (IsOperationBusy) return; if (_pendingExpense is not null) { ExpenseError = "لم تُحسم نتيجة العملية؛ أعد المحاولة للتحقق قبل الإغلاق."; return; } IsAddExpenseOpen = false; }

    [RelayCommand]
    private async Task SubmitExpenseAsync()
    {
        if (IsSubmittingExpense) return;
        if (_pendingExpense is not null) { IsSubmittingExpense = true; try { await CompleteExpenseAsync(_pendingExpense); } finally { IsSubmittingExpense = false; } return; }
        if (!CashInput.TryParse(ExpenseAmountText, out var amountEgp) || amountEgp <= 0)
        {
            ExpenseError = "أدخل مبلغًا صحيحًا أكبر من صفر.";
            return;
        }
        if (string.IsNullOrWhiteSpace(ExpenseDescription))
        {
            ExpenseError = "أدخل بيان المصروف.";
            return;
        }

        IsSubmittingExpense = true;
        ExpenseError = null;
        try
        {
            if (_pendingExpense is not null) { await CompleteExpenseAsync(_pendingExpense); return; }

            string? approvalId = null;
            string? approverUserId = null;

            if (ExpenseNeedsApproval)
            {
                if (ExpenseManagerPin.Length < 4)
                {
                    ExpenseError = "أدخل رمز المدير المخوّل باعتماد هذا المصروف.";
                    return;
                }
                // One call, not two: the server checks the PIN and decides who approved.
                var approval = await _session.Api.IssueManagerApprovalAsync(
                    new IssueManagerApprovalRequest(ExpenseManagerPin, "expenses_add_drawer", ExpenseDescription));
                if (!approval.Success || approval.Value is null)
                {
                    ExpenseError = approval.Error ?? "رمز المدير غير صحيح أو غير مخوّل باعتماد هذا المصروف.";
                    return;
                }
                approvalId = approval.Value.ApprovalId;
                approverUserId = approval.Value.ApproverUserId;
            }

            var request = new AddExpenseRequest(
                RequestId: _ExpenseRequestId, ShiftId: _session.ShiftId!, Category: ExpenseCategory,
                AmountPiastres: amountEgp, Description: ExpenseDescription,
                PaymentAccountId: "tre-drawer", CreatedByUserId: _session.CurrentUser!.Id,
                ManagerApprovalId: approvalId, ManagerApproverUserId: approverUserId);
            await CompleteExpenseAsync(request);
        }
        finally
        {
            IsSubmittingExpense = false;
        }
    }
    private AddExpenseRequest? _pendingExpense;
    private string _ExpenseRequestId = Guid.NewGuid().ToString("N");
    private async Task CompleteExpenseAsync(AddExpenseRequest request)
    {
        var wasUnresolved = _pendingExpense is not null;
        _pendingExpense = request;
        Remember(ExpenseOperation, request);
        RefreshOperationState();
        var result = await _session.Api.AddExpenseAsync(request);
        if (result.Success || (!wasUnresolved && !result.OutcomeUnknown)) { _pendingExpense = null; Remember(ExpenseOperation, null); }
        NoteRetryOutcome(ExpenseOperation, wasUnresolved, result.Success, result.OutcomeUnknown, result.Error);
        if (result.Success) _ExpenseRequestId = Guid.NewGuid().ToString("N");
        RefreshOperationState();
        if (!result.Success || result.Value is null)
        {
            ExpenseError = result.Error ?? "تعذر تسجيل المصروف.";
            return;
        }

        IsAddExpenseOpen = false;
        // UI review 2026-11-24: the dialog used to just vanish; the till's last-action line confirms it.
        LastSaleNote = $"تم تسجيل مصروف {CashInput.Display(request.AmountPiastres)} ج";
    }

}
