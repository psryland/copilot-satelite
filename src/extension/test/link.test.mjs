import assert from "node:assert/strict";
import { test } from "node:test";
import { BridgeLink, RetryDelays } from "../link.mjs";

const Session = { session_id: "a".repeat(32), instance_id: "b".repeat(32) };
const Config = { pipe_name: "satelite-test", session: Session, host_session_id: "host-session" };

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

// Records what each attempt said when it opened, which is the property these guards are really about.
function Dialler(outcomes)
{
	const attempts = [];
	const connect = async (pipe_name, hello) =>
	{
		attempts.push({ pipe_name, hello });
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

// Describes an attempt as either the token it presented or the session it enrolled as, so the assertions read
// as the sequence of claims the link made.
function Claim(attempt)
{
	return attempt.hello.token ?? `enrol:${attempt.hello.session.instance_id}`;
}

// A session that has just started holds no token, because only it knows which session it is and the bridge has
// had nowhere to write one.
test("the first connection enrols rather than presenting a token", async () =>
{
	const dialler = Dialler([FakeClient()]);
	const link = new BridgeLink(Config, { connect: dialler.connect, wait: Waiter().wait });

	await link.Start();

	assert.deepEqual(dialler.attempts, [{
		pipe_name: "satelite-test",
		hello: { session: Session, host_session_id: "host-session" },
	}]);
});

// The bridge hands over a replacement token on every connection, and that is cheaper for it to check than an
// enrolment, so a reconnection presents it when it has one.
test("a reconnection presents the renewal it was given", async () =>
{
	const first = FakeClient("renewal-1");
	const dialler = Dialler([first, FakeClient("renewal-2")]);
	const link = new BridgeLink(Config, { connect: dialler.connect, wait: Waiter().wait });

	await link.Start();
	first.Drop();
	await Settle();

	assert.deepEqual(dialler.attempts.map(Claim), [`enrol:${Session.instance_id}`, "renewal-1"]);
	assert.equal(link.Client.Renewal, "renewal-2");
});

// A connection closed before it was greeted leaves no renewal behind. Enrolling needs nothing, so losing the
// token is not the end of the link the way it used to be.
test("a connection that was never greeted enrols again instead of giving up", async () =>
{
	const first = FakeClient(null);
	const dialler = Dialler([first, FakeClient("renewal-2")]);
	const gone = [];
	const link = new BridgeLink(Config, { connect: dialler.connect, wait: Waiter().wait });
	link.OnGone(error => gone.push(error));

	await link.Start();
	first.Drop("refused");
	await Settle();

	assert.deepEqual(dialler.attempts.map(Claim), [`enrol:${Session.instance_id}`, `enrol:${Session.instance_id}`]);
	assert.equal(gone.length, 0);
});

// A bridge that restarted has forgotten the renewal and would refuse it, so rather than guessing whether it
// survived, every failed attempt falls back to enrolling, which cannot be refused for that reason.
test("a refused or unreachable bridge is retried by enrolling", async () =>
{
	const first = FakeClient("renewal-1");
	const dialler = Dialler([first, new Error("ENOENT"), new Error("ENOENT"), FakeClient("renewal-2")]);
	const waiter = Waiter();
	const link = new BridgeLink(Config, { connect: dialler.connect, wait: waiter.wait });

	await link.Start();
	first.Drop();
	await Settle();

	const enrol = `enrol:${Session.instance_id}`;
	assert.deepEqual(dialler.attempts.map(Claim), [enrol, "renewal-1", enrol, enrol]);
	assert.deepEqual(waiter.waited, RetryDelays.slice(0, 3));
});

// Exhausting the quick attempts reports the outage but keeps trying at the final cadence.
test("a bridge that remains unavailable is reported once and still reconnects", async () =>
{
	const first = FakeClient("renewal-1");
	const replacement = FakeClient("renewal-2");
	const dialler = Dialler([first, ...RetryDelays.map(() => new Error("ENOENT")), replacement]);
	const gone = [];
	const waiter = Waiter();
	const link = new BridgeLink(Config, { connect: dialler.connect, wait: waiter.wait });
	link.OnGone(error => gone.push(error));

	await link.Start();
	first.Drop();
	await Settle();

	assert.equal(dialler.attempts.length, RetryDelays.length + 2);
	assert.equal(gone.length, 1);
	assert.equal(link.Client, replacement);
	assert.equal(waiter.waited.at(-1), RetryDelays.at(-1));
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

// The tray application is not a startup service, so a session usually starts before the bridge exists. That
// must leave the session working and waiting, not fail its extension.
test("a bridge that is not running yet does not fail the session", async () =>
{
	const dialler = Dialler([new Error("no pipe"), FakeClient()]);
	const waiter = Waiter();
	const attached = [];
	const link = new BridgeLink(Config, { connect: dialler.connect, wait: waiter.wait });
	link.OnAttach(client => { attached.push(client); });

	await link.Start();
	await Settle();

	assert.equal(attached.length, 1);
	assert.deepEqual(dialler.attempts.map(Claim), [`enrol:${Session.instance_id}`, `enrol:${Session.instance_id}`]);
});

// A bridge absent at startup is reported after the quick attempts, while the next background attempt may attach.
test("a bridge absent at startup is reported without ending recovery", async () =>
{
	const replacement = FakeClient();
	const dialler = Dialler([...RetryDelays.map(() => new Error("no pipe")), new Error("no pipe"), replacement]);
	const gone = [];
	const link = new BridgeLink(Config, { connect: dialler.connect, wait: Waiter().wait });
	link.OnGone(error => { gone.push(error); });

	await link.Start();
	await Settle();

	assert.equal(gone.length, 1);
	assert.equal(gone[0].message, "no pipe");
	assert.equal(link.Client, replacement);
});
