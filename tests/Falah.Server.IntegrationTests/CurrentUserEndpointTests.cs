namespace Falah.Server.IntegrationTests;

using System.Net;
using System.Net.Http.Json;
using Falah.Application.Users;
using Falah.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>Owner, 2026-12-27: «لما بغير الصلاحيات مش بتتحدث هي بتستني الكاشير يسجل خروج و بعدها يسجل دخول». A station asks
/// GET /api/auth/me about once a minute and shows the permissions as they are now. The answer is the session's own user only,
/// read from the database at the time of asking; no session, no answer.</summary>
public class CurrentUserEndpointTests : IAsyncLifetime
{
    private FalahApiFactory _factory = default!;
    private string _cashierId = default!;

    public async Task InitializeAsync()
    {
        _factory = new FalahApiFactory();
        _cashierId = await _factory.SeedUserAsync("كاشير", "cashier", "pos");
    }

    public Task DisposeAsync() { _factory.Dispose(); return Task.CompletedTask; }

    private HttpClient AuthedAs(string userId)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _factory.TokenFor(userId));
        return client;
    }

    [Fact]
    public async Task A_session_reads_its_own_permissions_as_they_are_now()
    {
        var client = AuthedAs(_cashierId);
        var before = await client.GetFromJsonAsync<UserSummaryDto>("/api/auth/me");
        Assert.Equal(_cashierId, before!.Id);
        Assert.Equal(new[] { "pos" }, before.Permissions.ToArray());

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FalahDbContext>();
            Assert.StartsWith("FalahTest_", db.Database.GetDbConnection().Database);
            var user = await db.Users.SingleAsync(u => u.Id == _cashierId);
            user.Permissions = "pos,orders_view_all";
            await db.SaveChangesAsync();
        }

        var after = await client.GetFromJsonAsync<UserSummaryDto>("/api/auth/me");
        Assert.Equal(new[] { "pos", "orders_view_all" }, after!.Permissions.ToArray());
    }

    [Fact]
    public async Task Without_a_session_there_is_no_answer()
    {
        var response = await _factory.CreateClient().GetAsync("/api/auth/me");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
