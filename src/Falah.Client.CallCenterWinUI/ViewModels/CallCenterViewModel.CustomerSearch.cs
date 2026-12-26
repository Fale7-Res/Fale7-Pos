using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Falah.Application.Customers;
using Falah.Client.Ordering;

namespace Falah.Client.CallCenterWinUI.ViewModels;

/// <summary>
/// Owner, 2026-12-25 (the customer bar): one search box. Digits are the phone - typed into it they are the caller's number,
/// and from 3 digits they also search the phones; letters search names and streets. One row per saved address; Enter takes
/// the first. Any other text empties the bar (name, address, service), the items stay. The same file in both order-taking
/// apps, namespace aside.
/// </summary>
public partial class CallCenterViewModel
{
    [ObservableProperty] private string _customerSearchText = "";
    public ObservableCollection<CustomerSearchRowDto> CustomerSearchResults { get; } = new();
    [ObservableProperty] private bool _isCustomerSearchOpen;
    /// <summary>The search got no answer - said so, so an empty list is never read as "no such customer".</summary>
    [ObservableProperty] private string? _customerSearchError;

    /// <summary>A customer was taken from the search: the view moves the focus to the menu search.</summary>
    public event EventHandler? CustomerChosen;

    private static readonly TimeSpan CustomerSearchPause = TimeSpan.FromMilliseconds(250);
    private long _customerSearchVersion;
    /// <summary>The text the rows on show were found for.</summary>
    private string? _customerSearchResultsFor;
    private bool _searchTextFollowsPhone;
    private bool _searchDrivesPhone;

    partial void OnCustomerSearchTextChanged(string value)
    {
        if (_searchTextFollowsPhone) return;
        var text = (value ?? "").Trim();
        var version = ++_customerSearchVersion;
        _searchDrivesPhone = true;
        try
        {
            if (IsPhoneText(text)) { if (!CallerPhone.SameDigits(text, CustomerPhone)) CustomerPhone = text; }
            else ForgetCallerForSearch();
        }
        finally { _searchDrivesPhone = false; }
        if (IsSearchable(text)) _ = SearchCustomersAfterPauseAsync(text, version);
        else CloseCustomerSearch();
    }

    /// <summary>Not this caller any more: nothing of theirs stays but the items.</summary>
    private void ForgetCallerForSearch()
    {
        CustomerPhone = "";
        CustomerName = "";
        ClearAddressForm();
    }

    /// <summary>The number changed elsewhere (a basket put back, a new order): the search box shows it, and searches nothing.</summary>
    private void FollowPhoneInSearch(string phone)
    {
        if (_searchDrivesPhone || (IsPhoneText(CustomerSearchText.Trim()) && CallerPhone.SameDigits(CustomerSearchText, phone))) return;
        ++_customerSearchVersion;
        _searchTextFollowsPhone = true;
        try { CustomerSearchText = phone ?? ""; }
        finally { _searchTextFollowsPhone = false; }
        CloseCustomerSearch();
    }

    private void CloseCustomerSearch()
    {
        CustomerSearchResults.Clear();
        _customerSearchResultsFor = null;
        CustomerSearchError = null;
        IsCustomerSearchOpen = false;
    }

    private async Task SearchCustomersAfterPauseAsync(string text, long version)
    {
        await Task.Delay(CustomerSearchPause);
        if (version == _customerSearchVersion) await SearchCustomersNowAsync(text, version);
    }

    private async Task SearchCustomersNowAsync(string text, long version)
    {
        var result = await _session.Api.SearchCustomersAsync(text);
        if (version != _customerSearchVersion) return;   // typed further meanwhile: an older answer is not shown
        CustomerSearchResults.Clear();
        if (result.Success && result.Value is not null)
        {
            foreach (var row in result.Value) CustomerSearchResults.Add(row);
            CustomerSearchError = null;
        }
        else CustomerSearchError = $"تعذر البحث - مش معناه إن مفيش عميل. اكتب الرقم كامل. ({result.Error ?? "السيرفر لم يرد"})";
        _customerSearchResultsFor = text;
        IsCustomerSearchOpen = true;
    }

    /// <summary>Enter in the search box: the first row, or a new customer with the typed number when there is none.</summary>
    [RelayCommand]
    private async Task PickFirstSearchResultAsync()
    {
        if (!CanEditOperation) return;
        var text = CustomerSearchText.Trim();
        if (CustomerId is not null && IsPhoneText(text) && CallerPhone.SameDigits(text, CustomerPhone))
        {
            CloseCustomerSearch();
            OnCustomerChosen();
            return;
        }
        if (_customerSearchResultsFor != text && IsSearchable(text)) await SearchCustomersNowAsync(text, ++_customerSearchVersion);
        // A search that failed is not «no such customer»: its warning stays and nothing new is started.
        if (CustomerSearchError is not null) { IsCustomerSearchOpen = true; return; }
        if (CustomerSearchResults.Count > 0) await PickCustomerSearchResultAsync(CustomerSearchResults[0]);
        else StartNewCustomerFromSearch();
    }

    [RelayCommand]
    private async Task PickCustomerSearchResultAsync(CustomerSearchRowDto? row)
    {
        if (row is null || !CanEditOperation) return;
        ++_customerSearchVersion;
        CloseCustomerSearch();
        _searchTextFollowsPhone = true;
        try { CustomerSearchText = row.Phone; }
        finally { _searchTextFollowsPhone = false; }
        if (!CallerPhone.SameDigits(CustomerPhone, row.Phone)) CustomerPhone = row.Phone;
        if (CustomerId is null) await LookupCustomerCommand.ExecuteAsync(null);
        // A failed lookup is not a customer chosen: its warning stays in sight.
        if (CustomerId is null || !CallerPhone.SameDigits(CustomerPhone, row.Phone)) return;
        if (row.AddressId is { } addressId && SavedAddressCards.FirstOrDefault(c => c.Address.Id == addressId) is { } card) PickAddress(card);
        OnCustomerChosen();
    }

    /// <summary>«+ زبون جديد بالرقم ده».</summary>
    [RelayCommand]
    private void StartNewCustomerFromSearch()
    {
        var text = CustomerSearchText.Trim();
        ++_customerSearchVersion;
        CloseCustomerSearch();
        if (IsPhoneText(text) && !CallerPhone.SameDigits(text, CustomerPhone)) CustomerPhone = text;
    }

    /// <summary>Digits (Arabic or not), with the spaces, dashes or plus a number may be written with.</summary>
    private static bool IsPhoneText(string text) =>
        text.Length > 0 && text.All(c => char.IsDigit(c) || c is ' ' or '-' or '+') && text.Any(char.IsDigit);

    private static bool IsSearchable(string text) =>
        IsPhoneText(text) ? CallerPhone.Digits(text).Length >= 3 : text.Count(char.IsLetter) >= 2;
}
