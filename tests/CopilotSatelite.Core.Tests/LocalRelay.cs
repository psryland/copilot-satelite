using CopilotSatelite.Relay;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace CopilotSatelite.Core.Tests;

// A real relay served on a free loopback port, so tests exercise the same pipe the machines use in production.
internal sealed class LocalRelay : IAsyncDisposable
{
	private readonly WebApplication m_app;

	// The address machines connect to, in the form the clients expect (trailing slash, ws scheme).
	public Uri Uri { get; }

	private LocalRelay(WebApplication app, Uri uri)
	{
		// Hold the running app so disposing the fixture stops it.
		m_app = app;
		Uri = uri;
	}

	public static async Task<LocalRelay> StartAsync(RelayLimits? limits = null)
	{
		// Port zero lets the OS choose a free port; the bound address is read back once the server is listening.
		var app = RelayApp.Create(["--urls", "http://127.0.0.1:0"], limits);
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
