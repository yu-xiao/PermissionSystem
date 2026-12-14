namespace PermissionSystem.Api.Middlewares;

public sealed class SignalRAccessTokenMiddleware
{
    private readonly RequestDelegate _next;

    public SignalRAccessTokenMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path;
        if ((path.Equals("/hubs/notifications") || path.Equals("/hubs/ai")) &&
            string.IsNullOrWhiteSpace(context.Request.Headers.Authorization) &&
            context.Request.Query.TryGetValue("access_token", out var accessToken) &&
            accessToken.Count == 1 && !string.IsNullOrWhiteSpace(accessToken[0]))
        {
            context.Request.Headers.Authorization = $"Bearer {accessToken}";
        }

        await _next(context);
    }
}
