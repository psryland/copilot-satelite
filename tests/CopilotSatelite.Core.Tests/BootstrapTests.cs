using System.IO.Pipes;
using System.Text;
using CopilotSatelite.Core;

namespace CopilotSatelite.Core.Tests;

public class BootstrapTests
{
	[Fact]
	public void A_connection_presenting_no_token_cannot_claim_a_session()
	{
		var registry = new BootstrapRegistry();
		registry.Issue(Make.Session());

		var error = Assert.Throws<BootstrapException>(() => registry.Redeem(null));
		Assert.Equal(EBootstrapFailure.UnknownToken, error.Reason);
	}

	[Fact]
	public void A_guessed_token_is_refused()
	{
		var registry = new BootstrapRegistry();
		registry.Issue(Make.Session());

		var error = Assert.Throws<BootstrapException>(() => registry.Redeem(Ids.New()));
		Assert.Equal(EBootstrapFailure.UnknownToken, error.Reason);
	}

	[Fact]
	public void A_valid_token_establishes_the_session_it_was_issued_for()
	{
		var registry = new BootstrapRegistry();
		var session = Make.Session();
		var token = registry.Issue(session);

		var identity = registry.Redeem(token.Secret);

		Assert.Equal(session, identity.Session);
	}

	[Fact]
	public void A_token_captured_from_a_config_file_cannot_open_a_second_connection()
	{
		var registry = new BootstrapRegistry();
		var token = registry.Issue(Make.Session());
		registry.Redeem(token.Secret);

		var error = Assert.Throws<BootstrapException>(() => registry.Redeem(token.Secret));
		Assert.Equal(EBootstrapFailure.UnknownToken, error.Reason);
	}

	[Fact]
	public void A_stale_config_file_left_by_an_earlier_generation_cannot_claim_the_session()
	{
		var registry = new BootstrapRegistry();
		var session_id = Ids.New();
		var first = registry.Issue(new SessionRef(session_id, Ids.New()));
		registry.Issue(new SessionRef(session_id, Ids.New()));

		var error = Assert.Throws<BootstrapException>(() => registry.Redeem(first.Secret));
		Assert.Equal(EBootstrapFailure.GenerationReplaced, error.Reason);
	}

	[Fact]
	public void An_expired_token_is_refused_rather_than_honoured_late()
	{
		var clock = new FakeClock(DateTimeOffset.UtcNow);
		var registry = new BootstrapRegistry(clock) { Lifetime = TimeSpan.FromMinutes(5) };
		var token = registry.Issue(Make.Session());

		clock.Advance(TimeSpan.FromMinutes(6));

		var error = Assert.Throws<BootstrapException>(() => registry.Redeem(token.Secret));
		Assert.Equal(EBootstrapFailure.TokenExpired, error.Reason);
	}

	[Fact]
	public void A_connection_is_given_the_token_it_will_need_to_reconnect()
	{
		var registry = new BootstrapRegistry();
		var session = Make.Session();
		var identity = registry.Redeem(registry.Issue(session).Secret);

		var renewal = registry.Renew(identity);

		Assert.NotEqual(renewal.Secret, identity.Session.InstanceId);
		Assert.Equal(session, registry.Redeem(renewal.Secret).Session);
	}

	// Renewal exists so a dropped pipe does not cost a session its identity, but it must not become a standing
	// credential: each one is spent by the reconnection that uses it.
	[Fact]
	public void A_renewal_token_is_spent_by_the_reconnection_that_uses_it()
	{
		var registry = new BootstrapRegistry();
		var identity = registry.Redeem(registry.Issue(Make.Session()).Secret);
		var renewal = registry.Renew(identity);
		registry.Redeem(renewal.Secret);

		var error = Assert.Throws<BootstrapException>(() => registry.Redeem(renewal.Secret));
		Assert.Equal(EBootstrapFailure.UnknownToken, error.Reason);
	}

	// A session that has reloaded is a different generation. Renewing on the old connection would hand the
	// departed extension a way back in, claiming a session that has already moved on.
	[Fact]
	public void A_connection_whose_session_has_since_reloaded_cannot_renew()
	{
		var registry = new BootstrapRegistry();
		var session_id = Ids.New();
		var identity = registry.Redeem(registry.Issue(new SessionRef(session_id, Ids.New())).Secret);
		registry.Issue(new SessionRef(session_id, Ids.New()));

		var error = Assert.Throws<BootstrapException>(() => registry.Renew(identity));
		Assert.Equal(EBootstrapFailure.GenerationReplaced, error.Reason);
	}

	// Forgetting a session must take its renewal with it, or unsharing would leave a working credential behind.
	[Fact]
	public void Forgetting_a_session_invalidates_the_renewal_it_was_holding()
	{
		var registry = new BootstrapRegistry();
		var session = Make.Session();
		var identity = registry.Redeem(registry.Issue(session).Secret);
		var renewal = registry.Renew(identity);

		registry.Forget(session);

		var error = Assert.Throws<BootstrapException>(() => registry.Redeem(renewal.Secret));
		Assert.Equal(EBootstrapFailure.UnknownToken, error.Reason);
	}

	[Fact]
	public void A_connection_cannot_act_as_a_session_it_did_not_authenticate_as()
	{
		var registry = new BootstrapRegistry();
		var session = Make.Session();
		var identity = registry.Redeem(registry.Issue(session).Secret);

		Assert.Throws<BootstrapException>(() => BootstrapRegistry.RequireOwnSession(identity, Make.Session()));
	}

	[Fact]
	public void A_connection_may_act_as_itself()
	{
		var registry = new BootstrapRegistry();
		var session = Make.Session();
		var identity = registry.Redeem(registry.Issue(session).Secret);

		BootstrapRegistry.RequireOwnSession(identity, session);
	}
}

// Advancing time explicitly keeps the expiry test deterministic instead of depending on a real delay.
internal sealed class FakeClock(DateTimeOffset now) : TimeProvider
{
	private DateTimeOffset m_now = now;

	public override DateTimeOffset GetUtcNow()
	{
		return m_now;
	}

	public void Advance(TimeSpan span)
	{
		m_now += span;
	}
}

// The pipe is exercised for real rather than mocked, because the properties worth proving here are that the
// listener refuses an unauthenticated connection and that a frame survives the actual transport.
public sealed class LocalEndpointTests : IDisposable
{
	// A pipe test that hangs must fail rather than stall the suite, so every wait is bounded.
	private readonly CancellationTokenSource m_cancel = new(TimeSpan.FromSeconds(15));

	private static string PipeName()
	{
		return $"satelite-test-{Ids.New()}";
	}

	public void Dispose()
	{
		m_cancel.Dispose();
	}

	[Fact]
	public async Task A_local_connection_must_bootstrap_before_it_can_send_anything()
	{
		var registry = new BootstrapRegistry();
		registry.Issue(Make.Session());

		var name = PipeName();
		var endpoint = new LocalEndpoint(name, registry);
		using var listener = endpoint.CreateListener();

		var accept = endpoint.AcceptAsync(listener, m_cancel.Token);

		using (var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
		{
			await client.ConnectAsync(m_cancel.Token);
			var writer = new StreamWriter(client, new UTF8Encoding(false)) { AutoFlush = true };
			await writer.WriteLineAsync(Ids.New());

			await Assert.ThrowsAsync<BootstrapException>(() => accept);
		}
	}

	[Fact]
	public async Task A_bootstrapped_connection_carries_a_frame_end_to_end()
	{
		var registry = new BootstrapRegistry();
		var session = Make.Session();
		var token = registry.Issue(session);

		var name = PipeName();
		var endpoint = new LocalEndpoint(name, registry);
		using var listener = endpoint.CreateListener();

		var accept = endpoint.AcceptAsync(listener, m_cancel.Token);

		using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
		await client.ConnectAsync(m_cancel.Token);

		var writer = new StreamWriter(client, new UTF8Encoding(false)) { AutoFlush = true };
		await writer.WriteLineAsync(token.Secret);

		using var connection = await accept;
		Assert.Equal(session, connection.Identity.Session);

		// The frame is sent before the peer returns to its read loop. A pipe with no buffer would deadlock here,
		// so this also covers the buffering rule rather than only the round trip.
		var sent = Control.Frame(EControlKind.Status, Ids.New(), new StatusResult(false, null, []));
		await writer.WriteLineAsync(Control.Serialize(sent));

		var received = await connection.ReceiveAsync(m_cancel.Token).WaitAsync(TimeSpan.FromSeconds(10), m_cancel.Token);
		Assert.Equal(sent.CorrelationId, received!.CorrelationId);
	}

	[Fact]
	public async Task A_bootstrapped_connection_is_told_how_to_reconnect_before_anything_else()
	{
		var registry = new BootstrapRegistry();
		var session = Make.Session();
		var token = registry.Issue(session);

		var name = PipeName();
		var endpoint = new LocalEndpoint(name, registry);
		using var listener = endpoint.CreateListener();

		var accept = endpoint.AcceptAsync(listener, m_cancel.Token);

		using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
		await client.ConnectAsync(m_cancel.Token);

		var writer = new StreamWriter(client, new UTF8Encoding(false)) { AutoFlush = true };
		await writer.WriteLineAsync(token.Secret);

		using var connection = await accept;

		var reader = new StreamReader(client, Encoding.UTF8);
		var line = await reader.ReadLineAsync(m_cancel.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(10), m_cancel.Token);
		var frame = Control.Deserialize(line!);

		Assert.Equal(EControlKind.Welcome, frame.Kind);

		// The token offered is a working one for this same session, which is the whole point of sending it.
		var welcome = Control.Read<WelcomeNotice>(frame);
		Assert.Equal(session, registry.Redeem(welcome.RenewalToken).Session);
	}

	[Fact]
	public async Task A_frame_this_build_cannot_parse_is_refused_rather_than_ignored()
	{
		var registry = new BootstrapRegistry();
		var token = registry.Issue(Make.Session());

		var name = PipeName();
		var endpoint = new LocalEndpoint(name, registry);
		using var listener = endpoint.CreateListener();

		var accept = endpoint.AcceptAsync(listener, m_cancel.Token);

		using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
		await client.ConnectAsync(m_cancel.Token);

		var writer = new StreamWriter(client, new UTF8Encoding(false)) { AutoFlush = true };
		await writer.WriteLineAsync(token.Secret);

		using var connection = await accept;
		await writer.WriteLineAsync("{\"version\":1,\"kind\":\"status\"}");

		await Assert.ThrowsAsync<ProtocolException>(() => connection.ReceiveAsync(m_cancel.Token).WaitAsync(TimeSpan.FromSeconds(10), m_cancel.Token));
	}
}
