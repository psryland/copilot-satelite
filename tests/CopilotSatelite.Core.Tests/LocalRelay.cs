using CopilotSatelite.Relay;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace CopilotSatelite.Core.Tests;

// A real relay served on a free loopback port, so tests exercise the same pipe the machines use in production.
// It grants one client, whose endpoint is Endpoint, unless told which clients to grant.
internal sealed class LocalRelay : IAsyncDisposable
{
	// The token the default client holds.
	public const string Token = "test-client-token";

	private readonly WebApplication m_app;

	// The address machines connect to, in the form the clients expect (trailing slash, ws scheme).
	public Uri Uri { get; }

	// The relay as the default client reaches it.
	public RelayEndpoint Endpoint => As(Token);

	private LocalRelay(WebApplication app, Uri uri)
	{
		// Hold the running app so disposing the fixture stops it.
		m_app = app;
		Uri = uri;
	}

	// The relay as reached with any token, granted or not.
	public RelayEndpoint As(string token)
	{
		return new RelayEndpoint(Uri, token);
	}

	// Starts a relay that grants the given tokens, by client name, or just the default client when none are given.
	public static async Task<LocalRelay> StartAsync(RelayLimits? limits = null, IReadOnlyDictionary<string, string>? tokens = null)
	{
		// The relay is given hashes, as it would be in production, never the tokens themselves.
		tokens ??= new Dictionary<string, string> { ["test"] = Token };
		var access = new RelayAccess(tokens.ToDictionary(pair => pair.Key, pair => RelayAccess.Hash(pair.Value)));

		// Port zero lets the OS choose a free port; the bound address is read back once the server is listening.
		var app = RelayApp.Create(["--urls", "http://127.0.0.1:0"], access, limits);
		await app.StartAsync();

		var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
		var uri = new Uri(address.Replace("http://", "ws://", StringComparison.Ordinal).TrimEnd('/') + "/");
		return new LocalRelay(app, uri);
	}

	public async ValueTask DisposeAsync()
	{
		// Stop serving, then release the host.
		await m_app.StopAsync();
		await m_app.DisposeAsync();
	}
}
