using Microsoft.Extensions.Logging;

namespace CopilotSatelite.Relay;

// Builds the relay web application. Separate from the entry point so tests can host the relay on a local port.
public static class RelayApp
{
	// The versioned route both ends connect to, followed by the pipe key.
	public const string PipePath = "/v1/pipe/{key}";

	// Builds the relay. Only the clients in the access list can open a pipe; with an empty list nobody can.
	public static WebApplication Create(string[] args, RelayAccess access, RelayLimits? limits = null)
	{
		// All state is in memory, so the relay must run as a single instance.
		ArgumentNullException.ThrowIfNull(access);
		var builder = WebApplication.CreateBuilder(args);
		builder.Services.AddSingleton(TimeProvider.System);
		builder.Services.AddSingleton(access);
		builder.Services.AddSingleton(limits ?? new RelayLimits());
		builder.Services.AddSingleton<Switchboard>();

		// Per-request framework logging is turned down because every log line is stored and billed, and a stream of
		// refused requests would otherwise turn into a stream of log charges.
		builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
		var app = builder.Build();

		// Say once how many clients are allowed, so an operator can see at a glance that a relay is closed.
		var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Relay");
		if (access.Count == 0)
			log.LogWarning("No clients are configured in {Variable}; every connection will be refused.", RelayAccess.Variable);
		else
			log.LogInformation("{Count} client(s) may use this relay.", access.Count);

		// Keep-alive pings stop idle pipes being cut by network middleboxes. There is no pong timeout, because a
		// waiting end is not being read and would miss its pongs; the wait limit bounds an abandoned end instead.
		app.UseWebSockets(new WebSocketOptions
		{
			KeepAliveInterval = TimeSpan.FromSeconds(20),
		});

		// The health check reveals nothing but that the relay is running, so it needs no token.
		app.MapGet("/healthz", () => "ok");
		app.Map(PipePath, async (HttpContext context, string key, Switchboard switchboard) =>
		{
			// The token is checked before anything else, so a client without one learns nothing about the relay and
			// never reaches the switchboard: it cannot wait at a pipe, discover a partner, or have bytes carried.
			var client = access.Authenticate(context.Request.Headers.Authorization);
			if (client is null)
			{
				context.Response.StatusCode = StatusCodes.Status401Unauthorized;
				context.Response.Headers.WWWAuthenticate = "Bearer";
				return;
			}

			// Only well-formed WebSocket upgrades are served.
			if (!context.WebSockets.IsWebSocketRequest || !Switchboard.IsKey(key))
			{
				context.Response.StatusCode = StatusCodes.Status400BadRequest;
				return;
			}

			// Refuse before accepting when this client or the relay is full.
			if (!switchboard.TryOpen(client))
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
				switchboard.Closed(client);
			}
		});

		return app;
	}
}
