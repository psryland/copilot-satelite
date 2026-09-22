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
	public void A_connection_cannot_send_messages_as_a_session_it_did_not_authenticate_as()
	{
		var registry = new BootstrapRegistry();
		var session = Make.Session();
		var identity = registry.Redeem(registry.Issue(session).Secret);

		var impersonation = Make.Envelope(source: Make.Session(), target: session);

		Assert.Throws<BootstrapException>(() => BootstrapRegistry.RequireOwnEndpoint(identity, impersonation));
	}

	[Fact]
	public void A_connection_may_send_messages_as_itself()
	{
		var registry = new BootstrapRegistry();
		var session = Make.Session();
		var identity = registry.Redeem(registry.Issue(session).Secret);

		BootstrapRegistry.RequireOwnEndpoint(identity, Make.Envelope(source: session));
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
	public async Task A_bootstrapped_connection_carries_a_task_end_to_end()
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
		var sent = Make.Envelope(source: session);
		await writer.WriteLineAsync(Protocol.Serialize(sent));

		var received = await connection.ReceiveAsync(m_cancel.Token).WaitAsync(TimeSpan.FromSeconds(10), m_cancel.Token);
		Assert.Equal(sent.MessageId, received!.MessageId);
	}

	[Fact]
	public async Task A_bootstrapped_connection_still_cannot_send_as_another_session()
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
		await writer.WriteLineAsync(Protocol.Serialize(Make.Envelope(source: Make.Session())));

		await Assert.ThrowsAsync<BootstrapException>(() => connection.ReceiveAsync(m_cancel.Token).WaitAsync(TimeSpan.FromSeconds(10), m_cancel.Token));
	}
}
