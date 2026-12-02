using Microsoft.AspNetCore.HttpOverrides;

namespace CopilotSatelite.Relay;

// Builds the relay web application. Separate from the entry point so tests can host the relay on a local port.
public static class RelayApp
{
	// The versioned route both ends connect to, followed by the pipe key.
	public const string PipePath = "/v1/pipe/{key}";

	public static WebApplication Create(string[] args, RelayLimits? limits = null)
	{
		// All state is in memory, so the relay must run as a single instance.
		var builder = WebApplication.CreateBuilder(args);
		builder.Services.AddSingleton(TimeProvider.System);
		builder.Services.AddSingleton(limits ?? new RelayLimits());
		builder.Services.AddSingleton<Switchboard>();
		builder.Services.Configure<ForwardedHeadersOptions>(options =>
		{
			// In Azure Container Apps the container is reachable only through the platform ingress, which appends the
			// client address to X-Forwarded-For. A limit of one takes only that right-most entry, so a client cannot
			// choose its own address. The ingress has no fixed address, so the known proxy lists are cleared.
			options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
			options.ForwardLimit = 1;
			options.KnownIPNetworks.Clear();
			options.KnownProxies.Clear();
		});
		var app = builder.Build();

		// Forwarded headers are honoured only behind the Container Apps ingress, which sets CONTAINER_APP_NAME.
		// Anywhere else the header could come from a client and would let it escape the per-address limit.
		if (Environment.GetEnvironmentVariable("CONTAINER_APP_NAME") is { Length: > 0 })
			app.UseForwardedHeaders();

		// Keep-alive pings stop idle pipes being cut by network middleboxes. There is no pong timeout, because a
		// waiting end is not being read and would miss its pongs; the wait limit bounds an abandoned end instead.
		app.UseWebSockets(new WebSocketOptions
		{
			KeepAliveInterval = TimeSpan.FromSeconds(20),
		});

		app.MapGet("/", () => "Copilot Satelite relay");
		app.MapGet("/healthz", () => "ok");
		app.Map(PipePath, async (HttpContext context, string key, Switchboard switchboard) =>
		{
			// Only well-formed WebSocket upgrades are served.
			if (!context.WebSockets.IsWebSocketRequest || !Switchboard.IsKey(key))
			{
				context.Response.StatusCode = StatusCodes.Status400BadRequest;
				return;
			}

			// Refuse before accepting when this address or the relay is full.
			var address = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
			if (!switchboard.TryOpen(address))
			{
				context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
				return;
			}

			// Serve the connection until its pipe ends.
			try
			{
				using var socket = await context.WebSockets.AcceptWebSocketAsync();
				await switchboard.ServeAsync(key, socket, context.RequestAborted);
			}
			finally
			{
				switchboard.Closed(address);
			}
		});

		return app;
	}
}
