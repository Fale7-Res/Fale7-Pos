using System.Net;
using Falah.Client.CashierWinUI.Services;
using Falah.Client.CashierWinUI.ViewModels;
using Xunit;

namespace Falah.Client.Tests;

/// <summary>Audit 2026-12-02: the shell asks for the order queue every 30 seconds to show its badge. The server answers that only to someone who
/// holds «pos» or «delivery_manage»; a user with neither (an accountant with reports) got a refusal on every tick for the whole session.</summary>
public sealed class QueueBadgePermissionTests
{
    private sealed class Handler(List<string> paths) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            paths.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        }
    }

    private static (ShellViewModel Shell, List<string> Paths) Shell(params string[] permissions)
    {
        var paths = new List<string>();
        var session = new AppSession(new ApiClient(new HttpClient(new Handler(paths)) { BaseAddress = new Uri("http://fixture.invalid") }))
        { CurrentUser = new("u1", "مستخدم", "accountant", permissions) };
        return (new ShellViewModel(session, new HeaderViewModel()), paths);
    }

    [Fact]
    public async Task A_user_who_cannot_read_the_queue_never_asks_for_it()
    {
        var (shell, paths) = Shell("reports_view");

        await shell.RefreshQueueBadgeAsync();

        Assert.DoesNotContain(paths, p => p.StartsWith("/api/orders/queue"));
    }

    [Theory]
    [InlineData("pos")]
    [InlineData("delivery_manage")]
    [InlineData("all")]
    public async Task Whoever_may_read_the_queue_gets_its_badge(string permission)
    {
        var (shell, paths) = Shell(permission);

        await shell.RefreshQueueBadgeAsync();

        Assert.Contains(paths, p => p == "/api/orders/queue");
    }
}
