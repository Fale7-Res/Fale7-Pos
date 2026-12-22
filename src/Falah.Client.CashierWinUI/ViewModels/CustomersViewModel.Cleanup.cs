using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Falah.Application.Customers;

namespace Falah.Client.CashierWinUI.ViewModels;

/// <summary>One saved address in the owner's cleanup list.</summary>
public sealed record DuplicateAddressRow(string CustomerId, CustomerAddressDto Address, bool IsConfirming)
{
    public string Text => Address.FullText + (string.IsNullOrWhiteSpace(Address.ServiceName) ? "" : $" - التوصيل: {Address.ServiceName}");
    public string LastUsedText => $"آخر استخدام: {Address.LastUsedAtUtc.ToLocalTime():dd/MM/yyyy}";
    public bool ShowsKeep => !IsConfirming;
    public string KeepName => $"خلّي العنوان ده وادمج الباقي فيه: {Text}";
    public string ConfirmName => $"أيوه، ادمج في: {Text}";
}

/// <summary>One customer's addresses that look like one place.</summary>
public sealed record DuplicateAddressGroupView(DuplicateAddressGroupDto Group, IReadOnlyList<DuplicateAddressRow> Rows)
{
    public string Title => $"{Group.Name} - {Group.Phone}";
}

/// <summary>
/// Owner, 2026-12-22 («شاشة تنظيف يدوسها المالك»): each customer's saved addresses that look like one place written twice
/// (the server decides which), side by side. «خلّي ده» keeps that one and, after a second press, folds the others into it.
/// Orders already sent keep their own address. Owner only - the server checks it too.
/// </summary>
public partial class CustomersViewModel
{
    public ObservableCollection<DuplicateAddressGroupView> DuplicateGroups { get; } = new();
    [ObservableProperty] private bool _isLoadingDuplicates;
    [ObservableProperty] private bool _isMergingAddresses;
    [ObservableProperty] private string? _cleanupMessage;
    [ObservableProperty] private string? _cleanupError;
    private string? _confirmingKeepId;

    public bool CanCleanAddresses => IsOwner;

    [RelayCommand]
    private async Task LoadDuplicateAddressesAsync()
    {
        if (!CanCleanAddresses || IsLoadingDuplicates) return;
        IsLoadingDuplicates = true;
        CleanupError = null;
        CleanupMessage = null;
        try
        {
            var result = await _session.Api.GetDuplicateAddressesAsync();
            if (!result.Success || result.Value is null) { CleanupError = result.Error ?? "تعذر تحميل العناوين المتكررة."; return; }
            _confirmingKeepId = null;
            ShowGroups(result.Value);
            CleanupMessage = result.Value.Count == 0 ? "مفيش عناوين متكررة - كل عميل عناوينه مختلفة." : $"{result.Value.Count} عميل عندهم عناوين شبه بعض.";
        }
        finally { IsLoadingDuplicates = false; }
    }

    private void ShowGroups(IEnumerable<DuplicateAddressGroupDto> groups)
    {
        var views = groups.Select(g => new DuplicateAddressGroupView(g,
            g.Addresses.Select(a => new DuplicateAddressRow(g.CustomerId, a, a.Id == _confirmingKeepId)).ToList())).ToList();
        DuplicateGroups.Clear();
        foreach (var view in views) DuplicateGroups.Add(view);
    }

    private IEnumerable<DuplicateAddressGroupDto> Groups => DuplicateGroups.Select(v => v.Group);

    [RelayCommand]
    private void AskKeepAddress(DuplicateAddressRow? row)
    {
        if (row is null || IsMergingAddresses) return;
        CleanupError = null;
        _confirmingKeepId = row.Address.Id;
        ShowGroups(Groups.ToList());
    }

    [RelayCommand]
    private void CancelKeepAddress()
    {
        _confirmingKeepId = null;
        ShowGroups(Groups.ToList());
    }

    [RelayCommand]
    private async Task ConfirmKeepAddressAsync(DuplicateAddressRow? row)
    {
        if (row is null || !CanCleanAddresses || IsMergingAddresses || _confirmingKeepId != row.Address.Id) return;
        var group = Groups.FirstOrDefault(g => g.CustomerId == row.CustomerId);
        if (group is null) return;
        IsMergingAddresses = true;
        CleanupError = null;
        try
        {
            var others = group.Addresses.Where(a => a.Id != row.Address.Id).Select(a => a.Id).ToList();
            var result = await _session.Api.MergeCustomerAddressesAsync(group.CustomerId, new MergeCustomerAddressesRequest(row.Address.Id, others));
            if (!result.Success) { CleanupError = result.Error ?? "تعذر دمج العناوين. حاول تاني."; return; }
            _confirmingKeepId = null;
            ShowGroups(Groups.Where(g => g.CustomerId != group.CustomerId).ToList());
            CleanupMessage = $"اتدمجت عناوين {group.Name} في عنوان واحد.";
            // The customer shown above, if it is this one, shows its addresses as they are now.
            if (Customer?.Id == group.CustomerId && result.Value is { } updated)
            {
                Customer = updated;
                Addresses.Clear();
                foreach (var a in updated.Addresses.OrderByDescending(a => a.LastUsedAtUtc)) Addresses.Add(a);
            }
        }
        finally { IsMergingAddresses = false; }
    }
}
