import assert from "node:assert/strict";
import { test } from "node:test";
import { Duplex } from "node:stream";
import { readFile } from "node:fs/promises";
import { createServer } from "node:net";
import { createInterface } from "node:readline";
import { BridgeClient, BridgeRefusal, NewId, Version } from "../bridge-client.mjs";

// A stand-in for the pipe. Writes are captured so a test can assert what actually crossed it, and lines can be
// pushed back to simulate the bridge answering.
function FakeSocket()
{
	const socket = new Duplex({
		read() {},
		write(chunk, encoding, done) { socket.written.push(chunk.toString()); done(); },
	});
	socket.written = [];
	socket.Answer = frame => socket.push(`${JSON.stringify(frame)}\n`);
	return socket;
}

function Sent(socket, index = 0)
{
	return JSON.parse(socket.written[index]);
}

// Waits for the client's reader to catch up rather than assuming a pushed line has already been processed.
function Settle()
{
	return new Promise(resolve => setImmediate(resolve));
}

// The bridge refuses any control frame on another version, so a mismatch disables every tool in every session.
// Reading the bridge's constant from source keeps the two sides from drifting apart unnoticed.
test("the client speaks the bridge's control version", async () =>
{
	// Find Control.Version in the bridge source, which is the only version the pipe accepts.
	const source = await readFile(new URL("../../CopilotSatelite.Core/Control.cs", import.meta.url), "utf8");
	const match = /public static class Control\s*\{[^}]*?public const int Version = (\d+);/s.exec(source);
	assert.ok(match, "Control.Version was not found in Control.cs");
	assert.equal(Version, Number(match[1]));

	// Every request must carry that version.
	const socket = FakeSocket();
	const client = new BridgeClient(socket);
	void client.Request("status", {});
	assert.equal(Sent(socket).version, Version);
});

// The bridge refuses a greeting on another version, so a session on an outdated extension is never chosen to serve a request it would ignore.
test("the greeting carries the control version", async () =>
{
	// Listen on a real pipe, because the greeting is written by Connect itself.
	const pipe_name = `satelite-test-${NewId()}`;
	const greeting = new Promise(resolve =>
	{
		const server = createServer(socket =>
		{
			createInterface({ input: socket }).once("line", line =>
			{
				resolve(JSON.parse(line));
				socket.destroy();
				server.close();
			});
		});
		server.listen(`\\\\.\\pipe\\${pipe_name}`);
	});

	const client = await BridgeClient.Connect(pipe_name, { token: "t" });
	assert.deepEqual(await greeting, { token: "t", version: Version });
	client.Dispose();
});

test("a request carries the caller's payload and its own correlation identifier", async () =>
{
	const socket = FakeSocket();
	const client = new BridgeClient(socket);

	const pending = client.Request("submit", { kind: "task" });
	const frame = Sent(socket);

	assert.equal(frame.kind, "submit");
	assert.deepEqual(frame.payload, { kind: "task" });
	assert.match(frame.correlation_id, /^[0-9a-f]{32}$/);

	socket.Answer({ version: 1, kind: "result", correlation_id: frame.correlation_id, payload: { message_id: "x" } });
	assert.deepEqual(await pending, { message_id: "x" });
});

// A delivery is unsolicited and can land at any moment. Matching answers by correlation identifier is what
// keeps one from being mistaken for the reply a caller is waiting on.
test("a delivery arriving mid-request does not answer the request", async () =>
{
	const socket = FakeSocket();
	const client = new BridgeClient(socket);
	const delivered = [];
	client.OnDelivery((message_id, message) => { delivered.push({ message_id, message }); });

	const pending = client.Request("status", {});
	const correlation_id = Sent(socket).correlation_id;

	socket.Answer({ version: 1, kind: "delivery", correlation_id: "d".repeat(32), payload: { message: { kind: "task" } } });
	await Settle();

	assert.equal(delivered.length, 1);
	assert.equal(delivered[0].message_id, "d".repeat(32));

	socket.Answer({ version: 1, kind: "result", correlation_id, payload: { peer_connected: true } });
	assert.deepEqual(await pending, { peer_connected: true });
});

// A refusal is about one request. The connection stays usable so the session can say which request failed and
// then carry on.
test("a refusal rejects only its own request and leaves the connection usable", async () =>
{
	const socket = FakeSocket();
	const client = new BridgeClient(socket);

	const refused = client.Request("submit", {});
	socket.Answer({ version: 1, kind: "failure", correlation_id: Sent(socket).correlation_id, payload: { reason: "There is no such binding." } });

	await assert.rejects(refused, error => error instanceof BridgeRefusal && /no such binding/.test(error.message));

	const next = client.Request("status", {});
	socket.Answer({ version: 1, kind: "result", correlation_id: Sent(socket, 1).correlation_id, payload: { peer_connected: false } });
	assert.deepEqual(await next, { peer_connected: false });
});

// A caller left awaiting an answer that can never come would hang, which is worse than being told the bridge
// has gone.
test("losing the connection fails everything still waiting", async () =>
{
	const socket = FakeSocket();
	const client = new BridgeClient(socket);
	const closed = [];
	client.OnClosed(error => closed.push(error));

	const first = client.Request("submit", {});
	const second = client.Request("status", {});

	// The expectations are attached before the connection drops, because the client fails pending requests the
	// moment it learns of the close and an assertion made afterwards would race that.
	const both = Promise.all([assert.rejects(first), assert.rejects(second)]);
	socket.destroy();
	await both;
	await Settle();

	assert.equal(closed.length, 1);
	await assert.rejects(client.Request("status", {}), /closed/);
});

// A frame this client cannot read is not evidence about any particular request, so it must not be treated as
// an answer to one.
test("an unreadable frame does not answer a pending request", async () =>
{
	const socket = FakeSocket();
	const client = new BridgeClient(socket);

	const pending = client.Request("status", {});
	socket.push("this is not json\n");
	await Settle();

	let settled = false;
	void pending.then(() => { settled = true; }, () => { settled = true; });
	await Settle();
	assert.equal(settled, false);

	socket.Answer({ version: 1, kind: "result", correlation_id: Sent(socket).correlation_id, payload: { ok: true } });
	assert.deepEqual(await pending, { ok: true });
});

// The bridge greets the connection before anything else. It is not an answer to anything, and the token it
// carries is what lets this session prove itself again if the pipe drops.
test("the bridge's greeting is remembered and answers nothing", async () =>
{
	const socket = FakeSocket();
	const client = new BridgeClient(socket);

	assert.equal(client.Renewal, null);

	const pending = client.Request("status", {});
	socket.Answer({ version: 1, kind: "welcome", correlation_id: "a".repeat(32), payload: { renewal_token: "next-token" } });
	await Settle();

	assert.equal(client.Renewal, "next-token");

	let settled = false;
	void pending.then(() => { settled = true; }, () => { settled = true; });
	await Settle();
	assert.equal(settled, false);

	socket.Answer({ version: 1, kind: "result", correlation_id: Sent(socket).correlation_id, payload: { ok: true } });
	assert.deepEqual(await pending, { ok: true });
});

test("an outcome is correlated by the message it is about", () =>
{
	const socket = FakeSocket();
	const client = new BridgeClient(socket);

	client.Report("d".repeat(32), "admitted", "runtime-9");

	const frame = Sent(socket);
	assert.equal(frame.kind, "result");
	assert.equal(frame.correlation_id, "d".repeat(32));
	assert.deepEqual(frame.payload, { state: "admitted", runtime_message_id: "runtime-9" });
});

test("a tray connect request is handled and acknowledged", async () =>
{
	const socket = FakeSocket();
	const client = new BridgeClient(socket);
	const offers = [];
	client.OnConnect(offer => { offers.push(offer); });

	socket.Answer({
		version: 1,
		kind: "connect",
		correlation_id: "c".repeat(32),
		payload: { share_id: "s".repeat(32), label: "Build fixes", peer_name: "DEV-PC" },
	});
	await Settle();
	await Settle();

	assert.deepEqual(offers, [{ share_id: "s".repeat(32), label: "Build fixes", peer_name: "DEV-PC" }]);
	const response = Sent(socket);
	assert.equal(response.kind, "result");
	assert.equal(response.correlation_id, "c".repeat(32));
	assert.deepEqual(response.payload, { id: "s".repeat(32) });
});

test("a refused tray connect request returns its reason", async () =>
{
	const socket = FakeSocket();
	const client = new BridgeClient(socket);
	client.OnConnect(() => { throw new Error("already connected"); });

	socket.Answer({
		version: 1,
		kind: "connect",
		correlation_id: "c".repeat(32),
		payload: { share_id: "s".repeat(32), label: "Build fixes", peer_name: "DEV-PC" },
	});
	await Settle();
	await Settle();

	const response = Sent(socket);
	assert.equal(response.kind, "failure");
	assert.equal(response.correlation_id, "c".repeat(32));
	assert.deepEqual(response.payload, { reason: "already connected" });
});

test("repository, model, spawn and archive requests are answered by their handlers", async () =>
{
	// Every handler answers.
	const socket = FakeSocket();
	const client = new BridgeClient(socket);
	const projects = [{ id: "p1", name: "Physics", repository: null }];
	const models = [{ id: "m1", name: "Model One" }];
	const archived = [];
	client.OnRepositories(async () => projects);
	client.OnModels(async () => models);
	client.OnSpawn(async request => `host-${request.name}`);
	client.OnArchive(async id => { archived.push(id); });

	socket.Answer({ version: 1, kind: "repositories", correlation_id: "r".repeat(32), payload: {} });
	socket.Answer({ version: 1, kind: "models", correlation_id: "m".repeat(32), payload: {} });
	socket.Answer({ version: 1, kind: "spawn", correlation_id: "s".repeat(32), payload: { project_id: "p1", name: "Work", prompt: "Go" } });
	socket.Answer({ version: 1, kind: "archive", correlation_id: "a".repeat(32), payload: { host_session_id: "host-1" } });
	await Settle();
	await Settle();

	assert.deepEqual(Sent(socket, 0), { version: Version, kind: "result", correlation_id: "r".repeat(32), payload: { projects } });
	assert.deepEqual(Sent(socket, 1), { version: Version, kind: "result", correlation_id: "m".repeat(32), payload: { models } });
	assert.deepEqual(Sent(socket, 2), { version: Version, kind: "result", correlation_id: "s".repeat(32), payload: { host_session_id: "host-Work" } });
	assert.deepEqual(Sent(socket, 3), { version: Version, kind: "result", correlation_id: "a".repeat(32), payload: { id: "host-1" } });
	assert.deepEqual(archived, ["host-1"]);
});

test("session inventory requests return the app IDs or an explicit failure", async () =>
{
	// A failed app query must not be reported as an empty inventory.
	const socket = FakeSocket();
	const client = new BridgeClient(socket);
	client.OnSessionInventory(async () => ["a".repeat(32)]);
	socket.Answer({ version: Version, kind: "session_inventory", correlation_id: "a".repeat(32), payload: {} });
	await Settle();
	assert.deepEqual(Sent(socket).payload, { session_ids: ["a".repeat(32)] });

	// Refuse the next query without modifying the previous inventory's meaning.
	client.OnSessionInventory(async () =>
	{
		// Keep the app's failure reason intact across the local pipe.
		throw new Error("App unavailable");
	});
	socket.Answer({ version: Version, kind: "session_inventory", correlation_id: "b".repeat(32), payload: {} });
	await Settle();
	assert.equal(Sent(socket, 1).kind, "failure");
	assert.match(Sent(socket, 1).payload.reason, /App unavailable/);
	client.Dispose();
});

test("a binding-ended notice names its binding without completing a pending request", async () =>
{
	// A delayed notice must remain scoped to the revoked binding, not whichever binding is current later.
	const socket = FakeSocket();
	const client = new BridgeClient(socket);
	const notices = [];
	client.OnBindingEnded(notice => notices.push(notice));
	const pending = client.Request("status", {});
	const request = Sent(socket);
	const notice = { binding_id: "old-binding", reason: "share_revoked" };
	socket.Answer({ version: Version, kind: "binding_ended", correlation_id: request.correlation_id, payload: notice });
	socket.Answer({ version: Version, kind: "result", correlation_id: request.correlation_id, payload: { bindings: [] } });
	assert.deepEqual(await pending, { bindings: [] });
	await Settle();
	assert.deepEqual(notices, [notice]);
	assert.deepEqual(Sent(socket, 1).payload, { id: "old-binding" });
	client.Dispose();
});

test("a spawn request without a handler is refused", async () =>
{
	const socket = FakeSocket();
	new BridgeClient(socket);

	socket.Answer({ version: 1, kind: "spawn", correlation_id: "s".repeat(32), payload: { project_id: null, name: "Work", prompt: "Go" } });
	await Settle();
	await Settle();

	const response = Sent(socket);
	assert.equal(response.kind, "failure");
	assert.deepEqual(response.payload, { reason: "This session cannot start sessions." });
});
