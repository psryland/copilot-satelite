import { BridgeClient } from "./bridge-client.mjs";

// How long to wait before each reconnection attempt. The bridge is a local process, so an outage is usually a
// restart measured in seconds; the delays lengthen so a bridge that is gone for good is not polled forever.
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

	// Called when the session can no longer reach its bridge and will not try again, which is a state only a
	// human can clear by re-registering the session.
	OnGone(handler)
	{
		this.m_on_gone = handler;
	}

	get Client()
	{
		return this.m_client;
	}

	// Opens the first connection using the token the bridge wrote into this session's configuration.
	async Start()
	{
		await this.Adopt(await this.m_connect(this.m_config.pipe_name, this.m_config.bootstrap_token));
	}

	async Adopt(client)
	{
		this.m_client = client;
		client.OnClosed(error => { void this.Recover(error); });
		await this.m_on_attach?.(client);
	}

	// A closed connection took its token with it. Without a renewal there is nothing left to prove which
	// session this is, so the human is told rather than a loop being run that can only be refused.
	async Recover(error)
	{
		if (this.m_stopped)
			return;

		const renewal = this.m_client?.Renewal ?? null;
		this.m_client = null;
		if (renewal === null)
		{
			this.m_on_gone?.(error);
			return;
		}

		for (const delay of RetryDelays)
		{
			await this.m_wait(delay);
			if (this.m_stopped)
				return;

			try
			{
				await this.Adopt(await this.m_connect(this.m_config.pipe_name, renewal));
				return;
			}
			catch
			{
				// The bridge is not listening yet. The renewal is only spent by a connection that reaches it,
				// so the same one is presented on the next attempt.
			}
		}

		this.m_on_gone?.(error);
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
