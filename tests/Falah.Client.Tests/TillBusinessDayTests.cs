using System.Net;
using System.Text;
using System.Text.Json;
using Falah.Client.CashierWinUI.Services;
using Falah.Client.CashierWinUI.ViewModels;
using Falah.Domain.Common;
using Xunit;

namespace Falah.Client.Tests;

/// <summary>Owner, 2026-11-28: «الصلاحيات تتفعل بجد» - a cashier granted «إغلاق يوم العمل» / «إعادة فتح يوم العمل»
/// closes and reopens the business day from the till's open-shift card, with no management screen.</summary>
[Collection(RetainedRequestStorageCollection.Name)]
public sealed class TillBusinessDayTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "falah-tillday-" + Guid.NewGuid().ToString("N"));
    private readonly IRetainedRequestStore? _previous = RetainedRequestStorage.Current;

    public TillBusinessDayTests() => RetainedRequestStorage.Current = new FileRetainedRequestStore(_dir);

    public void Dispose()
    {
        RetainedRequestStorage.Current = _previous;
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request);
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    /// <summary>A small server: one business day, its blockers and checklist; what was posted is recorded.</summary>
    private sealed class Server
    {
        public string DayStatus = "open";
        public bool OpenShift = true;
        public HashSet<string> Done = new();
        public Func<int, HttpResponseMessage?>? CloseAnswer;
        public List<(string Path, JsonElement Body)> Posted = new();
        private int _closeCalls;
        public static readonly string Today = BusinessClock.Today().ToString("yyyy-MM-dd");

        private string Day => $$"""{"id":"day-1","businessDate":"{{Today}}","status":"{{DayStatus}}","closeRevision":0,"snapshotId":null}""";

        public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r)
        {
            var path = r.RequestUri!.AbsolutePath;
            if (r.Method == HttpMethod.Get)
                return path switch
                {
                    "/api/business-day/current" => DayStatus == "closed" ? Json("""{"error":"لا يوجد يوم عمل مفتوح حاليًا."}""", HttpStatusCode.NotFound) : Json(Day),
                    "/api/business-days" => Json($"[{Day}]"),
                    "/api/business-day/day-1/close-blockers" => Json(Blockers()),
                    "/api/business-day/day-1/checklist" => Json(Checklist()),
                    _ => Json("[]"),
                };
            Posted.Add((path, JsonDocument.Parse(await r.Content!.ReadAsStringAsync()).RootElement.Clone()));
            if (path.StartsWith("/api/business-day/day-1/checklist/"))
            {
                var item = path["/api/business-day/day-1/checklist/".Length..];
                if (!Done.Add(item)) Done.Remove(item);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            if (path == "/api/business-day/day-1/close")
            {
                if (CloseAnswer?.Invoke(++_closeCalls) is { } answer) return answer;
                DayStatus = "closed";
                return Json($$"""{"id":"snap-1","businessDayId":"day-1","closeRevision":1,"authoritative":true,"businessDate":"{{Today}}","closedBy":"كاشير"}""");
            }
            if (path == "/api/business-day/day-1/reopen") { DayStatus = "reopened"; return Json(Day); }
            if (path == "/api/shifts/open")
                return DayStatus == "closed"
                    ? Json($$"""{"error":"يوم العمل {{Today}} مُغلق بالفعل. لا يمكن فتح وردية عليه إلا بعد إعادة فتحه أو بدء يوم جديد بواسطة المدير."}""", HttpStatusCode.UnprocessableEntity)
                    : Json("""{"shiftId":"s2","shiftName":"مسائية","wasReplayed":false}""");
            return Json("{}");
        }

        private string Blockers()
        {
            var list = new List<string>();
            if (OpenShift) list.Add("""{"code":"OPEN_SHIFT","entityType":"shift","entityId":"s1","message":"توجد وردية كاشير غير مغلقة."}""");
            foreach (var id in new[] { "close-shifts", "close-drawer" }.Where(i => !Done.Contains(i)))
                list.Add($$"""{"code":"CHECKLIST_INCOMPLETE","entityType":"checklist","entityId":"{{id}}","message":"بند الإغلاق غير مكتمل"}""");
            return "[" + string.Join(",", list) + "]";
        }

        private string Checklist() => "[" + string.Join(",",
            Item("close-shifts", "مراجعة إغلاق كل الورديات", true), Item("close-drawer", "عد درج النقدية", true), Item("close-review", "مراجعة المرتجعات والمصروفات", false)) + "]";

        private string Item(string id, string label, bool required) =>
            $$"""{"id":"{{id}}","label":"{{label}}","phase":"Closing","required":{{(required ? "true" : "false")}},"completed":{{(Done.Contains(id) ? "true" : "false")}}}""";
    }

    private static (AppSession Session, Server Server) Station(params string[] permissions)
    {
        var server = new Server();
        var http = new HttpClient(new Handler(server.SendAsync)) { BaseAddress = new Uri("http://fixture.invalid") };
        var session = new AppSession(new ApiClient(http)) { CurrentUser = new("u1", "الكاشير", "cashier", permissions) };
        return (session, server);
    }

    // Owner, 2026-12-02: each thing that keeps the day open has a button to the screen that resolves it.
    [Fact]
    public async Task What_keeps_the_day_open_has_a_button_to_its_screen_and_the_dialog_steps_aside()
    {
        var (session, _) = Station("pos", "shifts_open_own", "business_day_close");
        var opened = new List<(string, string?)>();
        session.NavigateToScreen = (key, intent) => { opened.Add((key, intent)); return true; };
        var day = new TillBusinessDayViewModel(session);
        await day.OpenCloseDayCommand.ExecuteAsync(null);

        var row = Assert.Single(day.BlockerRows);          // the shift still open
        Assert.True(row.HasAction);
        day.ResolveBlockerCommand.Execute(row);

        Assert.Equal(new (string, string?)[] { ("shifts", null) }, opened);
        Assert.False(day.IsOpen);
    }

    [Fact]
    public void A_pending_transfer_button_asks_the_till_itself_to_show_the_pending_transfers()
    {
        var (session, _) = Station("pos", "business_day_close");
        var opened = new List<string>();
        session.NavigateToScreen = (key, _) => { opened.Add(key); return true; };
        var day = new TillBusinessDayViewModel(session);
        var asked = new List<string>();
        day.PendingRequested += intent => asked.Add(intent);

        day.ResolveBlockerCommand.Execute(BlockerRow.For(new("PENDING_ELECTRONIC_PAYMENT", "order", "o1", "تحويل إنستاباي لسه ما اتأكدش")));

        Assert.Equal(new[] { BlockerRow.PendingTransfers }, asked);
        Assert.Empty(opened);                              // the till is the screen - nothing else opens
    }

    [Fact]
    public async Task A_screen_that_cannot_be_opened_says_so_and_the_dialog_stays()
    {
        var (session, _) = Station("pos", "shifts_open_own", "business_day_close");
        session.NavigateToScreen = (_, _) => false;
        var day = new TillBusinessDayViewModel(session);
        await day.OpenCloseDayCommand.ExecuteAsync(null);

        day.ResolveBlockerCommand.Execute(Assert.Single(day.BlockerRows));

        Assert.Contains("مش مسموحلك", day.Error);
        Assert.True(day.IsOpen);
    }

    [Fact]
    public async Task With_the_permission_the_till_closes_the_day_once_nothing_keeps_it_open_and_the_checklist_is_ticked()
    {
        var (session, server) = Station("pos", "shifts_open_own", "business_day_close");
        var day = new TillBusinessDayViewModel(session);
        string? note = null;
        day.DayChanged += n => note = n;
        Assert.True(day.CanCloseDay);

        await day.OpenCloseDayCommand.ExecuteAsync(null);
        Assert.True(day.IsOpen);
        Assert.Equal("توجد وردية كاشير غير مغلقة.", Assert.Single(day.Blockers).Message);   // the checklist shows as ticks, not twice
        Assert.Equal(3, day.Checklist.Count);
        Assert.False(day.CanConfirmClose);

        server.OpenShift = false;   // the shift was closed meanwhile
        await day.ToggleChecklistItemCommand.ExecuteAsync(day.Checklist.Single(c => c.Id == "close-shifts"));
        await day.ToggleChecklistItemCommand.ExecuteAsync(day.Checklist.Single(c => c.Id == "close-drawer"));
        Assert.Empty(day.Blockers);
        Assert.True(day.CanConfirmClose);   // the optional item may stay unticked

        await day.ConfirmCloseDayCommand.ExecuteAsync(null);
        var close = server.Posted.Single(p => p.Path == "/api/business-day/day-1/close").Body;
        Assert.Equal("day-1", close.GetProperty("businessDayId").GetString());
        Assert.Equal("u1", close.GetProperty("actorUserId").GetString());
        Assert.False(day.IsOpen);
        Assert.Equal($"اتقفل يوم العمل {Server.Today}.", note);
    }

    [Fact]
    public async Task Without_the_permission_the_till_offers_no_close()
    {
        var (session, server) = Station("pos", "shifts_open_own");
        var day = new TillBusinessDayViewModel(session);

        Assert.False(day.CanCloseDay);
        await day.OpenCloseDayCommand.ExecuteAsync(null);
        Assert.False(day.IsOpen);
        Assert.Empty(server.Posted);
    }

    [Fact]
    public async Task A_lost_answer_is_asked_again_with_the_same_request_id()
    {
        var (session, server) = Station("pos", "business_day_close");
        server.OpenShift = false;
        server.Done.UnionWith(new[] { "close-shifts", "close-drawer" });
        server.CloseAnswer = n => n == 1 ? throw new HttpRequestException("timeout") : null;
        var day = new TillBusinessDayViewModel(session);
        await day.OpenCloseDayCommand.ExecuteAsync(null);

        await day.ConfirmCloseDayCommand.ExecuteAsync(null);
        Assert.True(day.IsOpen);
        Assert.True(day.IsUnresolved);
        await day.ConfirmCloseDayCommand.ExecuteAsync(null);

        var ids = server.Posted.Where(p => p.Path.EndsWith("/close")).Select(p => p.Body.GetProperty("requestId").GetString()).ToList();
        Assert.Equal(2, ids.Count);
        Assert.Equal(ids[0], ids[1]);
        Assert.False(day.IsOpen);
    }

    [Fact]
    public async Task A_shift_refused_on_todays_closed_day_offers_the_reopen_to_whoever_holds_it_and_then_opens()
    {
        var (session, server) = Station("pos", "shifts_open_own", "business_day_reopen");
        server.DayStatus = "closed";
        var vm = new CashierViewModel(session, new HeaderViewModel());

        vm.OpeningCashText = "1000";
        await vm.OpenShiftCommand.ExecuteAsync(null);
        Assert.Contains("مُغلق بالفعل", vm.OpenShiftError);
        Assert.True(vm.TillDay.OffersReopen);

        vm.TillDay.OpenReopenDayCommand.Execute(null);
        Assert.False(vm.TillDay.CanConfirmReopen);   // a reason is required
        vm.TillDay.ReopenReason = "فتحنا تاني بالليل";
        await vm.TillDay.ConfirmReopenDayCommand.ExecuteAsync(null);
        var reopen = server.Posted.Single(p => p.Path == "/api/business-day/day-1/reopen").Body;
        Assert.Equal("فتحنا تاني بالليل", reopen.GetProperty("reason").GetString());
        Assert.Null(vm.OpenShiftError);
        Assert.Contains("اتفتح يوم العمل", vm.TillDayNote);

        await vm.OpenShiftCommand.ExecuteAsync(null);
        Assert.Equal("s2", session.ShiftId);
    }

    [Fact]
    public async Task Without_the_reopen_permission_a_refused_shift_offers_nothing_more()
    {
        var (session, server) = Station("pos", "shifts_open_own");
        server.DayStatus = "closed";
        var vm = new CashierViewModel(session, new HeaderViewModel());

        vm.OpeningCashText = "1000";
        await vm.OpenShiftCommand.ExecuteAsync(null);

        Assert.NotNull(vm.OpenShiftError);
        Assert.False(vm.TillDay.OffersReopen);
        Assert.DoesNotContain(server.Posted, p => p.Path.EndsWith("/reopen"));
    }
}
