import { BridgeClient } from "./bridge-client.mjs";

// How long to wait before each reconnection attempt. The bridge is a local process, so an outage is usually a
// restart measured in seconds; later attempts continue at the final cadence without discarding session state.
export const RetryDelays = [250, 1000, 5000, 15000];

// Keeps a session attached to its bridge across a dropped pipe. The token that opened a connection is spent
// once it is used, so reconnecting relies on the renewal the bridge issued over the connection it replaced.
export class BridgeLink
{
	constructor(config, { connect = BridgeClient.Connect, wait = Delay } = {})
	{
		this.m_config = config;
		this.m_connect = connect;
		this.m_wait = wait;
		this.m_client = null;
		this.m_stopped = false;
		this.m_on_attach = null;
		this.m_on_gone = null;
	}

	// Called with each connection as it is established, including reconnections. The handler is what re-points
	// the session's runtime at the new connection and flushes whatever it held during the outage.
	OnAttach(handler)
	{
		this.m_on_attach = handler;
	}

	// Called once when the initial quick recovery attempts are exhausted. Reconnection continues in the
	// background so restarting the tray does not require rebinding or restarting the Copilot session.
	OnGone(handler)
	{
		this.m_on_gone = handler;
	}

	get Client()
	{
		return this.m_client;
	}

	// Opens the first connection by naming this session, because a session that has just started holds no
	// token: only it knows which session it is, so the bridge has nowhere to have written one. A session
	// usually starts before the tray application does, so failing to connect is an ordinary outage rather than
	// a failure to start: it is retried in the background so the session itself is never held up or broken.
	async Start()
	{
		try
		{
			await this.Adopt(await this.m_connect(this.m_config.pipe_name, {
				session: this.m_config.session,
				host_session_id: this.m_config.host_session_id,
			}));
		}
		catch (error)
		{
			void this.Recover(error);
		}
	}

	async Adopt(client)
	{
		this.m_client = client;
		client.OnClosed(error => { void this.Recover(error); });
		await this.m_on_attach?.(client);
	}

	// A closed connection took its token with it. The bridge hands over a replacement on every connection, so
	// there is usually one to present; when there is not, or it is refused, the session enrols again exactly as
	// it did when it started. Enrolling is always available, so losing the bridge is never final.
	async Recover(error)
	{
		if (this.m_stopped)
			return;

		let renewal = this.m_client?.Renewal ?? null;
		this.m_client = null;

		let attempt = 0;
		let reported = false;
		while (!this.m_stopped)
		{
			const delay = RetryDelays[Math.min(attempt, RetryDelays.length - 1)];
			await this.m_wait(delay);
			if (this.m_stopped)
				return;

			try
			{
				await this.Adopt(await this.m_connect(this.m_config.pipe_name, renewal !== null
					? { token: renewal }
					: { session: this.m_config.session, host_session_id: this.m_config.host_session_id }));
				return;
			}
			catch
			{
				// A renewal is spent only by a connection that reaches the bridge, so a failure to connect at
				// all leaves it good. A bridge that restarted has forgotten it, and refuses it rather than
				// failing to answer; either way the next attempt enrols, which it cannot refuse for that reason.
				renewal = null;
				++attempt;
				if (!reported && attempt >= RetryDelays.length)
				{
					reported = true;
					this.m_on_gone?.(error);
				}
			}
		}
	}

	Stop()
	{
		this.m_stopped = true;
		this.m_client?.Dispose();
		this.m_client = null;
	}
}

function Delay(milliseconds)
{
	return new Promise(resolve => setTimeout(resolve, milliseconds));
}
