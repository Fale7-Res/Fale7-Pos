using System.Net;
using Falah.Application.BusinessDay;
using Falah.Client.CashierWinUI.Services;
using Falah.Client.CashierWinUI.ViewModels;
using Xunit;

namespace Falah.Client.Tests;

/// <summary>
/// Owner, 2026-12-02: a transfer nobody confirmed, a driver's cash, an open shift or an unpaid pickup keeps the business day open - and
/// the screen only said so. Each blocker is a row with a button that opens the screen that resolves it, and the two numbers outside the
/// accounts on the treasury (transfers not confirmed, cash with drivers) open what is pending.
/// </summary>
public sealed class BlockerActionsTests
{
    private static CloseBlockerDto Blocker(string code) => new(code, "x", "id-1", "رسالة");

    [Theory]
    [InlineData("OPEN_SHIFT", "shifts", null)]
    [InlineData("PENDING_ELECTRONIC_PAYMENT", "cashier", BlockerRow.PendingTransfers)]
    [InlineData("UNCOLLECTED_PICKUP", "cashier", BlockerRow.AwaitingPickups)]
    [InlineData("UNSETTLED_DRIVER_CUSTODY", "delivery", null)]
    [InlineData("UNSETTLED_DRIVER_BALANCE", "delivery", null)]
    [InlineData("UNFINISHED_DELIVERY", "delivery", null)]
    public void A_blocker_opens_the_screen_that_resolves_it(string code, string screen, string? intent)
    {
        var row = BlockerRow.For(Blocker(code));

        Assert.True(row.HasAction);
        Assert.False(string.IsNullOrWhiteSpace(row.ActionLabel));
        Assert.Equal(screen, row.NavKey);
        Assert.Equal(intent, row.Intent);
    }

    [Theory]
    [InlineData("CHECKLIST_INCOMPLETE")]
    [InlineData("JOURNAL_INCOMPLETE")]
    [InlineData("RECONCILIATION_CRITICAL")]
    public void A_blocker_with_nothing_to_open_has_no_button(string code) =>
        Assert.False(BlockerRow.For(Blocker(code)).HasAction);

    private sealed class Handler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private static AppSession Session() =>
        new(new ApiClient(new HttpClient(new Handler()) { BaseAddress = new Uri("http://fixture.invalid") }))
        { CurrentUser = new("actor", "مدير", "manager", new[] { "all" }) };

    [Fact]
    public void Pressing_a_blockers_button_opens_its_screen_with_what_to_show()
    {
        var opened = new List<(string Key, string? Intent)>();
        var center = new ControlCenterViewModel(Session(), (key, intent) => { opened.Add((key, intent)); return true; });

        center.ResolveBlockerCommand.Execute(BlockerRow.For(Blocker("PENDING_ELECTRONIC_PAYMENT")));
        center.ResolveBlockerCommand.Execute(BlockerRow.For(Blocker("UNSETTLED_DRIVER_CUSTODY")));
        center.ResolveBlockerCommand.Execute(BlockerRow.For(Blocker("CHECKLIST_INCOMPLETE")));   // nothing to open

        Assert.Equal(new (string, string?)[] { ("cashier", BlockerRow.PendingTransfers), ("delivery", null) }, opened);
        Assert.Null(center.ActionError);
    }

    [Fact]
    public void A_screen_this_user_cannot_open_says_so_instead_of_doing_nothing()
    {
        var center = new ControlCenterViewModel(Session(), (_, _) => false);

        center.ResolveBlockerCommand.Execute(BlockerRow.For(Blocker("OPEN_SHIFT")));

        Assert.Contains("مش مسموحلك", center.ActionError);
    }

    [Fact]
    public void The_treasurys_two_outside_numbers_open_what_is_pending()
    {
        var opened = new List<(string Key, string? Intent)>();
        var treasury = new TreasuryViewModel(Session(), (key, intent) => { opened.Add((key, intent)); return true; });

        treasury.OpenPendingTransfersCommand.Execute(null);
        treasury.OpenDriverCustodyCommand.Execute(null);

        Assert.Equal(new (string, string?)[] { ("cashier", BlockerRow.PendingTransfers), ("delivery", null) }, opened);
        Assert.Null(treasury.JumpError);
    }

    [Fact]
    public void The_treasury_says_so_when_the_screen_is_not_this_users()
    {
        var treasury = new TreasuryViewModel(Session(), (_, _) => false);

        treasury.OpenDriverCustodyCommand.Execute(null);

        Assert.Contains("مش مسموحلك", treasury.JumpError);
    }
}
