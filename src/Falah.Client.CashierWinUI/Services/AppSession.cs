using Falah.Application.Users;

namespace Falah.Client.CashierWinUI.Services;

/// <summary>Shared, process-wide session state: who is logged in and which shift they are
/// operating under. Deliberately NOT persisted anywhere on this client - restarting the app means
/// logging in again, matching the reference app's own lock-screen-on-launch behavior.</summary>
public sealed class AppSession
{
    /// <summary>Owner, 2026-12-02: how any screen opens another (and what to show on it) - set by the shell. False when this user has no such
    /// screen, or an operation is still unresolved. The till's day dialog uses it for the buttons beside what keeps the day open.</summary>
    public Func<string, string?, bool>? NavigateToScreen { get; set; }

    public ApiClient Api { get; }
    public AppSession(ApiClient? api = null) => Api = api ?? new(Environment.GetEnvironmentVariable("FALAH_SERVER_URL") ?? "http://localhost:5151");
    public ManagementRecovery Recovery { get; } = new();
    public bool HasUnresolvedOperation => RetainedRequestStorage.Current?.RecoveryError is not null || _managementOperations.Count > 0 || _drafts.Values.Any(vm => !vm.CanEditOperation || vm.IsOperationBusy);
    private readonly HashSet<object> _managementOperations = new();
    public event Action? OperationStateChanged;

    public void TrackManagementOwner(IManagementRequestOwner owner) =>
        SetManagementOperationPending(owner, owner.RecoveryRequests.Any(r => r.HasPending));

    public void SetManagementOperationPending(object owner, bool pending)
    {
        var changed = pending ? _managementOperations.Add(owner) : _managementOperations.Remove(owner);
        Recovery.Refresh(_managementOperations.OfType<IManagementRequestOwner>());
        if (changed) OperationStateChanged?.Invoke();
    }
    private readonly Dictionary<string, ViewModels.CashierViewModel> _drafts = new();
    public ViewModels.CashierViewModel GetCashier(ViewModels.HeaderViewModel header)
    {
        var id = CurrentUser?.Id ?? throw new InvalidOperationException("Login required");
        if (!_drafts.TryGetValue(id, out var vm))
            _drafts[id] = vm = new ViewModels.CashierViewModel(this, header);
        return vm;
    }
    /// <summary>The signed-in user's till if one was opened, without opening one (used by «قفل»).</summary>
    public ViewModels.CashierViewModel? CurrentCashier =>
        CurrentUser is { } user && _drafts.TryGetValue(user.Id, out var vm) ? vm : null;
    /// <summary>Owner, 2026-12-27: what the server says about the signed-in user now (GET /api/auth/me). True only when it
    /// differs from what the station shows (same user; the permissions compared as a set), and then it replaces it.</summary>
    public bool ApplyCurrentUser(UserSummaryDto fresh)
    {
        if (CurrentUser is not { } now || now.Id != fresh.Id) return false;
        if (now.Name == fresh.Name && now.Role == fresh.Role && now.Permissions.ToHashSet(StringComparer.Ordinal).SetEquals(fresh.Permissions)) return false;
        CurrentUser = fresh;
        return true;
    }

    public UserSummaryDto? CurrentUser { get; set; }
    public string? ShiftId { get; set; }
    public string? ShiftName { get; set; }

    public bool HasPermission(string permission) =>
        CurrentUser is not null && (CurrentUser.Permissions.Contains("all") || CurrentUser.Permissions.Contains(permission));

    /// <summary>Whether the user at the till is someone who could issue a manager approval for
    /// <paramref name="action"/> themselves - the same rule as the server's
    /// <c>AuthorizationPolicy.CanIssueApproval</c>, which lets them authorise their own large discount
    /// or refund. The server decides; this only saves asking a manager for a manager's PIN.</summary>
    public bool CanApproveOwn(string action) =>
        CurrentUser is not null
        && (Falah.Domain.Authorization.UserManagementRules.IsRole(CurrentUser.Role, "owner")
            || Falah.Domain.Authorization.UserManagementRules.IsRole(CurrentUser.Role, "manager")
            || (Falah.Domain.Authorization.UserManagementRules.IsRole(CurrentUser.Role, "supervisor") && HasPermission(action)));
}
