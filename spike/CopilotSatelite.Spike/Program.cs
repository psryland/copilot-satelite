using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using copilot_satelite.spike;
using Microsoft.AspNetCore.Server.Kestrel.Https;

// The spike is explicit CLI setup plus a foreground bridge; it never modifies startup or firewall settings.
if (args.Length < 2)
{
	Console.Error.WriteLine("Usage: init <state-dir> <name> <port> [listen-address] | pair <state-dir> <peer-https-origin> <sha256-pin> | run <state-dir>");
	return 1;
}

var directory = Path.GetFullPath(args[1]);

// Setup mistakes are expected while following the runbook, so report them as a message rather than a crash dump.
try
{
	if (Setup(args, directory) is int setup_result)
		return setup_result;
}
catch (Exception error) when (error is ArgumentException or InvalidOperationException or FormatException or IOException)
{
	Console.Error.WriteLine(error.Message);
	return 1;
}

var config = Wire.Read<BridgeConfig>(Path.Combine(directory, "config.json"));
using var identity = Identity.Load(directory);
var local_pin = Identity.Pin(identity);
var store = new Store(Path.Combine(directory, "journal.json"));
using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false };
handler.ClientCertificates.Add(identity);
handler.ServerCertificateCustomValidationCallback = (_, certificate, _, _) => Identity.Matches(certificate, config.PeerPin);
using var peer = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
var builder = WebApplication.CreateSlimBuilder();
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(options => options.SingleLine = true);
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.ConfigureHttpJsonOptions(options =>
{
	options.SerializerOptions.PropertyNamingPolicy = Wire.Options.PropertyNamingPolicy;
	options.SerializerOptions.UnmappedMemberHandling = Wire.Options.UnmappedMemberHandling;
});
builder.WebHost.ConfigureKestrel(options =>
{
	options.Limits.MaxRequestBodySize = 96 * 1024;
	options.Listen(IPAddress.Parse(config.ListenAddress), config.Port, listen => listen.UseHttps(new HttpsConnectionAdapterOptions
	{
		ServerCertificate = identity,
		ClientCertificateMode = ClientCertificateMode.RequireCertificate,
		ClientCertificateValidation = (certificate, _, _) =>
			Identity.Matches(certificate, local_pin) || Identity.Matches(certificate, config.PeerPin),
	}));
});
var app = builder.Build();

// A peer certificate is never allowed to call local control endpoints, even on the same test PC.
app.Use(async (context, next) =>
{
	var certificate = await context.Connection.GetClientCertificateAsync();
	var local = context.Request.Path.StartsWithSegments("/local");
	var allowed = local
		? context.Connection.RemoteIpAddress is not null && IPAddress.IsLoopback(context.Connection.RemoteIpAddress) && Identity.Matches(certificate, local_pin)
		: context.Request.Path.StartsWithSegments("/peer") && Identity.Matches(certificate, config.PeerPin);
	if (!allowed)
	{
		context.Response.StatusCode = StatusCodes.Status403Forbidden;
		return;
	}
	try
	{
		await next(context);
	}
	catch (Exception error) when (error is ArgumentException or InvalidOperationException or JsonException or BadHttpRequestException)
	{
		app.Logger.LogWarning("Rejected {Path}: {Reason}", context.Request.Path, error.Message);
		context.Response.StatusCode = StatusCodes.Status409Conflict;
		await context.Response.WriteAsJsonAsync(new { error = error.Message });
	}
});

app.MapGet("/local/status", () => store.Status(config.DeviceId));
app.MapGet("/peer/status", () =>
{
	var status = store.Status(config.DeviceId);
	return new { status.DeviceId, status.Registration, status.Online, status.LastSeen };
});
app.MapPost("/local/activate", (Registration registration) =>
{
	store.Activate(registration);
	return Results.Ok(new { activated = true });
});
app.MapPost("/local/claim", (Registration registration) =>
	Results.Json(JsonSerializer.SerializeToElement(store.Claim(registration), Wire.Options), Wire.Options));
app.MapPost("/local/heartbeat", (Registration registration) =>
{
	store.Heartbeat(registration);
	return Results.Ok(new { online = true });
});
app.MapPost("/local/complete", (Completion completion) =>
{
	store.Complete(completion);
	return Results.Ok(new { recorded = true });
});
app.MapPost("/peer/messages", (Envelope message) =>
{
	store.Receive(message);
	return Results.Ok(new { accepted = true });
});
app.MapGet("/local/peer", async () =>
{
	if (config.PeerUrl is null)
		throw new InvalidOperationException("Configure and verify the peer fingerprint first.");

	return await peer.GetFromJsonAsync<JsonElement>(config.PeerUrl + "/peer/status", Wire.Options);
});
app.MapPost("/local/send", (LocalRequest request) =>
{
	store.RequireCurrent(request.Registration);
	if (config.PeerUrl is null)
		throw new InvalidOperationException("Configure and verify the peer fingerprint first.");

	// The caller fixes the target before submission, including when the peer is now offline.
	var envelope = store.Enqueue(request, request.Target);
	return Results.Ok(new { envelope.Id, state = "recorded" });
});

// Keep the worker attached to the foreground host. Transport retries never invoke the SDK.
var pump = Task.Run(async () =>
{
	var stopping = app.Lifetime.ApplicationStopping;
	try
	{
		while (!stopping.IsCancellationRequested)
		{
			var outgoing = store.Next();
			if (outgoing is not null && config.PeerUrl is not null)
			{
				try
				{
					using var response = await peer.PostAsJsonAsync(config.PeerUrl + "/peer/messages", outgoing.Message, Wire.Options, stopping);
					store.TransportResult(outgoing.Message.Id, response.IsSuccessStatusCode,
						response.IsSuccessStatusCode ? null : $"peer_http_{(int)response.StatusCode}");
				}
				catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
				{
					if (stopping.IsCancellationRequested)
						break;

					store.TransportResult(outgoing.Message.Id, false, error.GetType().Name);
				}
			}
			try
			{
				await Task.Delay(250, stopping);
			}
			catch (OperationCanceledException) when (stopping.IsCancellationRequested)
			{
				break;
			}
		}
	}
	catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
	{
		app.Logger.LogCritical(error, "Durable bridge state failed; stopping rather than accepting more work.");
		app.Lifetime.StopApplication();
		throw;
	}
});
await app.RunAsync();
await pump;
return 0;

// Dispatches the one-shot setup commands. Returns the process exit code, or null when the caller should continue into the bridge.
static int? Setup(string[] args, string directory)
{
	switch (args[0])
	{
		case "init":
		{
			if (args.Length is < 4 or > 5)
				throw new ArgumentException("init requires state-dir, name, port, and optional listen-address.");

			Identity.Initialize(directory, args[2], int.Parse(args[3]), args.Length == 5 ? args[4] : "127.0.0.1");
			return 0;
		}
		case "pair":
		{
			if (args.Length != 4)
				throw new ArgumentException("pair requires state-dir, peer HTTPS origin, and full fingerprint.");

			Identity.Pair(directory, args[2], args[3]);
			return 0;
		}
		case "run":
		{
			return null;
		}
		default:
		{
			throw new ArgumentException("Unknown spike command.");
		}
	}
}
