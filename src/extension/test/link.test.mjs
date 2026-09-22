import assert from "node:assert/strict";
import { test } from "node:test";
import { BridgeLink, RetryDelays } from "../link.mjs";

const Config = { pipe_name: "satelite-test", bootstrap_token: "first-token" };

// A connection that can be closed on demand. Renewal is what the bridge would have offered in its greeting.
function FakeClient(renewal = "renewal-1")
{
	const client = {
		Renewal: renewal,
		disposed: false,
		closed: null,
		OnClosed(handler) { client.closed = handler; },
		Dispose() { client.disposed = true; },
		Drop(reason = "pipe closed") { client.closed(new Error(reason)); },
	};
	return client;
}

// Records what token each attempt presented, which is the property these guards are really about.
function Dialler(outcomes)
{
	const attempts = [];
	const connect = async (pipe_name, token) =>
	{
		attempts.push({ pipe_name, token });
		const next = outcomes.shift();
		if (next instanceof Error)
			throw next;

		return next;
	};
	return { attempts, connect };
}

// Runs the retry loop without waiting out the real delays.
function Waiter()
{
	const waited = [];
	return { waited, wait: async milliseconds => { waited.push(milliseconds); } };
}

function Settle()
{
	return new Promise(resolve => setTimeout(resolve, 0));
}

test("the first connection presents the token from the configuration", async () =>
{
	const dialler = Dialler([FakeClient()]);
	const link = new BridgeLink(Config, { connect: dialler.connect, wait: Waiter().wait });

	await link.Start();

	assert.deepEqual(dialler.attempts, [{ pipe_name: "satelite-test", token: "first-token" }]);
});

// The configured token is spent by the connection that used it. Presenting it again would be refused, so a
// reconnection has to use the renewal the bridge issued over the connection it is replacing.
test("a reconnection presents the renewal, never the spent configuration token", async () =>
{
	const first = FakeClient("renewal-1");
	const dialler = Dialler([first, FakeClient("renewal-2")]);
	const link = new BridgeLink(Config, { connect: dialler.connect, wait: Waiter().wait });

	await link.Start();
	first.Drop();
	await Settle();

	assert.deepEqual(dialler.attempts.map(x => x.token), ["first-token", "renewal-1"]);
	assert.equal(link.Client.Renewal, "renewal-2");
});

// A bridge that refuses the renewal closes the connection before greeting it, so the replacement has no
// renewal of its own. There is nothing left to prove the session's identity with.
test("a connection that was never greeted ends the link instead of looping", async () =>
{
	const first = FakeClient(null);
	const dialler = Dialler([first]);
	const gone = [];
	const link = new BridgeLink(Config, { connect: dialler.connect, wait: Waiter().wait });
	link.OnGone(error => gone.push(error));

	await link.Start();
	first.Drop("refused");
	await Settle();

	assert.equal(dialler.attempts.length, 1, "no reconnection should have been attempted");
	assert.equal(gone.length, 1);
	assert.match(gone[0].message, /refused/);
});

// The bridge is usually restarting, so the same renewal is presented again: it is only spent by an attempt
// that actually reaches the bridge.
test("a bridge that is not listening yet is retried with the same renewal", async () =>
{
	const first = FakeClient("renewal-1");
	const dialler = Dialler([first, new Error("ENOENT"), new Error("ENOENT"), FakeClient("renewal-2")]);
	const waiter = Waiter();
	const link = new BridgeLink(Config, { connect: dialler.connect, wait: waiter.wait });

	await link.Start();
	first.Drop();
	await Settle();

	assert.deepEqual(dialler.attempts.map(x => x.token), ["first-token", "renewal-1", "renewal-1", "renewal-1"]);
	assert.deepEqual(waiter.waited, RetryDelays.slice(0, 3));
});

// A bridge that never comes back must not be polled forever; the human is told the session needs re-adding.
test("a bridge that never returns ends the link rather than retrying forever", async () =>
{
	const first = FakeClient("renewal-1");
	const dialler = Dialler(RetryDelays.map(() => new Error("ENOENT")));
	dialler.attempts.push();
	const gone = [];
	const link = new BridgeLink(Config, { connect: async (name, token) =>
	{
		if (token === "first-token")
			return first;

		return dialler.connect(name, token);
	}, wait: Waiter().wait });
	link.OnGone(error => gone.push(error));

	await link.Start();
	first.Drop();
	await Settle();

	assert.equal(dialler.attempts.length, RetryDelays.length);
	assert.equal(gone.length, 1);
});

// Every connection is handed over the same way, so the reconnected one is wired up exactly like the first.
test("each connection is handed to the session, including a replacement", async () =>
{
	const first = FakeClient("renewal-1");
	const second = FakeClient("renewal-2");
	const dialler = Dialler([first, second]);
	const attached = [];
	const link = new BridgeLink(Config, { connect: dialler.connect, wait: Waiter().wait });
	link.OnAttach(client => { attached.push(client); });

	await link.Start();
	first.Drop();
	await Settle();

	assert.deepEqual(attached, [first, second]);
});

// A session shutting down is not an outage. Reconnecting after it would reopen a link nobody is listening to.
test("a stopped link does not reconnect", async () =>
{
	const first = FakeClient("renewal-1");
	const dialler = Dialler([first, FakeClient("renewal-2")]);
	const link = new BridgeLink(Config, { connect: dialler.connect, wait: Waiter().wait });

	await link.Start();
	link.Stop();
	first.Drop();
	await Settle();

	assert.equal(dialler.attempts.length, 1);
	assert.equal(first.disposed, true);
});
