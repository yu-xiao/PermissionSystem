using Microsoft.AspNetCore.Http;
using PermissionSystem.Api.Middlewares;

namespace PermissionSystem.UnitTests.Authentication;

public sealed class SignalRAccessTokenMiddlewareTests
{
    [Theory]
    [InlineData("/hubs/ai")]
    [InlineData("/hubs/notifications")]
    public async Task HubRequest_ForwardsSingleCredentialToAuthentication(string path)
    {
        var credential = Guid.NewGuid().ToString("N");
        var header = await InvokeAsync(path, QueryString.Create("access_token", credential));

        Assert.Equal($"Bearer {credential}", header);
    }

    [Theory]
    [InlineData("/hubs/ai-helper")]
    [InlineData("/hubs/other")]
    [InlineData("/api/me")]
    [InlineData("/hubs/ai/other")]
    public async Task UnrelatedPaths_DoNotAcceptQueryCredentials(string path)
    {
        var header = await InvokeAsync(path, QueryString.Create("access_token", Guid.NewGuid().ToString("N")));

        Assert.Empty(header);
    }

    [Theory]
    [InlineData("")]
    [InlineData("?access_token=")]
    [InlineData("?access_token=%20")]
    [InlineData("?access_token=a&access_token=b")]
    public async Task MissingOrAmbiguousCredentials_AreNotForwarded(string query)
    {
        Assert.Empty(await InvokeAsync("/hubs/ai", new QueryString(query)));
    }

    [Fact]
    public async Task ExplicitAuthorizationHeader_TakesPrecedence()
    {
        var existing = $"Bearer {Guid.NewGuid():N}";
        var query = QueryString.Create("access_token", Guid.NewGuid().ToString("N"));

        Assert.Equal(existing, await InvokeAsync("/hubs/ai", query, existing));
    }

    private static async Task<string> InvokeAsync(string path, QueryString query, string? authorization = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Request.QueryString = query;
        if (authorization is not null)
            context.Request.Headers.Authorization = authorization;

        string? forwarded = null;
        var middleware = new SignalRAccessTokenMiddleware(next =>
        {
            forwarded = next.Request.Headers.Authorization.ToString();
            return Task.CompletedTask;
        });
        await middleware.InvokeAsync(context);
        Assert.NotNull(forwarded);
        return forwarded;
    }
}
