import test from "node:test";
import assert from "node:assert/strict";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { spawn, spawnSync } from "node:child_process";
import { once } from "node:events";
import { mkdir, mkdtemp, rm, readFile } from "node:fs/promises";
import { createServer } from "node:net";
import { X509Certificate } from "node:crypto";
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StdioClientTransport } from "@modelcontextprotocol/sdk/client/stdio.js";
import { BridgeClient, NewId, TlsRequest } from "../bridge-client.mjs";

const root = fileURLToPath(new URL("../../", import.meta.url));
const dll = path.join(root, "CopilotSatelite.Spike", "bin", "Debug", "net10.0-windows", "CopilotSatelite.Spike.dll");
const states = fileURLToPath(new URL("../../../.spike-state/", import.meta.url));

// Reserve an available loopback port without binding a public interface or changing firewall settings.
async function FreePort()
{
	const server = createServer();
	server.listen(0, "127.0.0.1");
	await once(server, "listening");
	const port = server.address().port;
	await new Promise(resolve => server.close(resolve));
	return port;
}

function Command(...args)
{
	const result = spawnSync("dotnet", [dll, ...args], { encoding: "utf8" });
	assert.equal(result.status, 0, result.stderr || result.stdout || String(result.error));
}

// Tests own every process they launch and stop only those exact children.
async function Start(directory)
{
	const child = spawn("dotnet", [dll, "run", directory], { stdio: ["ignore", "pipe", "pipe"] });
	let output = "";
	child.stdout.on("data", data => { output = (output + data).slice(-8192); });
	child.stderr.on("data", data => { output = (output + data).slice(-8192); });
	const bridge = await BridgeClient.Load(directory);
	for (let attempt = 0; attempt !== 100; ++attempt)
	{
		try
		{
			await bridge.Request("/local/status");
			return { child, bridge };
		}
		catch (error)
		{
			if (child.exitCode !== null || attempt === 99)
			{
				await Stop({ child });
				throw new Error(`Bridge failed to start: ${error.message}\n${output}`, { cause: error });
			}
			await new Promise(resolve => setTimeout(resolve, 100));
		}
	}
}

async function Stop(process_info)
{
	if (process_info?.child.exitCode === null)
	{
		const exited = once(process_info.child, "exit");
		process_info.child.kill();
		await exited;
	}
}

async function Wait(predicate)
{
	for (let attempt = 0; attempt !== 100; ++attempt)
	{
		const result = await predicate();
		if (result)
			return result;

		await new Promise(resolve => setTimeout(resolve, 50));
	}
	throw new Error("Expected bridge transition was not observed.");
}

test("real TLS bridges, official MCP, durable replay and generation fencing", { timeout: 60000 }, async t =>
{
	await mkdir(states, { recursive: true });
	const directory = await mkdtemp(path.join(states, "test-"));
	let left;
	let right;
	let mcp;
	t.after(async () =>
	{
		await mcp?.close();
		await Stop(left);
		await Stop(right);
		await rm(directory, { recursive: true });
	});
	const left_dir = path.join(directory, "left");
	const right_dir = path.join(directory, "right");
	const left_port = await FreePort();
	let right_port = await FreePort();
	while (right_port === left_port)
		right_port = await FreePort();

	Command("init", left_dir, "left-test", String(left_port));
	Command("init", right_dir, "right-test", String(right_port));
	const left_cert = await readFile(path.join(left_dir, "identity.pem"), "utf8");
	const right_cert = await readFile(path.join(right_dir, "identity.pem"), "utf8");
	const left_key = await readFile(path.join(left_dir, "identity.key"), "utf8");
	const left_pin = new X509Certificate(left_cert).fingerprint256.replaceAll(":", "");
	const right_pin = new X509Certificate(right_cert).fingerprint256.replaceAll(":", "");
	Command("pair", left_dir, `https://127.0.0.1:${right_port}`, right_pin);
	Command("pair", right_dir, `https://127.0.0.1:${left_port}`, left_pin);
	left = await Start(left_dir);
	right = await Start(right_dir);
	const proxy = { session_id: "disposable-proxy", instance_id: NewId() };
	const worker = { session_id: "disposable-worker", instance_id: NewId() };
	await right.bridge.Request("/local/activate", worker);

	// The actual SDK client/server handshake is exercised, not a handwritten MCP approximation.
	mcp = new Client({ name: "spike-test", version: "1" });
	await mcp.connect(new StdioClientTransport({
		command: process.execPath,
		args: [fileURLToPath(new URL("../mcp-server.mjs", import.meta.url))],
		env: { SATELITE_SPIKE_STATE: left_dir, SATELITE_SPIKE_SESSION: proxy.session_id, SATELITE_SPIKE_INSTANCE: proxy.instance_id },
		stderr: "pipe",
	}));
	assert.equal((await mcp.listTools()).tools.length, 3);
	assert.equal((await mcp.callTool({ name: "satelite_spike_activate", arguments: {} })).isError, undefined);
	const sent = await mcp.callTool({ name: "satelite_spike_send", arguments: { prompt: "harmless probe" } });
	assert.notEqual(sent.isError, true, JSON.stringify(sent));
	const sent_id = JSON.parse(sent.content[0].text).id;
	await Wait(async () => (await right.bridge.Request("/local/status")).inbox.find(x => x.id === sent_id));
	const delivery = await right.bridge.Request("/local/claim", worker);
	assert.equal(delivery.message.payload.prompt, "harmless probe");
	assert.equal(delivery.state, "claimed");
	assert.equal(await right.bridge.Request("/local/claim", worker), null);

	// Simulate a lost SDK acknowledgement and a killed bridge after its durable claim.
	await Stop(right);
	right = await Start(right_dir);
	assert.equal((await right.bridge.Request("/local/status")).online, false);
	assert.equal(await right.bridge.Request("/local/claim", worker), null);
	assert.equal((await right.bridge.Request("/local/status")).inbox[0].state, "claimed");
	await right.bridge.Request("/local/complete", { registration: worker, id: sent_id, state: "admission_unknown" });
	await assert.rejects(right.bridge.Request("/local/complete", {
		registration: worker, id: sent_id, state: "admitted", sdk_message_id: "different",
	}), /already settled/);

	const peer_url = `https://127.0.0.1:${right_port}`;
	const peer_request = (route, body) => TlsRequest(peer_url + route, left_cert, left_key, right_cert, body);
	await assert.rejects(peer_request("/local/status"), /403/);
	await peer_request("/peer/messages", delivery.message);
	assert.equal((await right.bridge.Request("/local/status")).inbox.length, 1);
	await assert.rejects(peer_request("/peer/messages", { ...delivery.message, payload: { prompt: "changed" } }), /different content/);

	// An offline peer cannot prevent durable local recording; replay retains the original target generation.
	await Stop(right);
	const offline_status = await mcp.callTool({ name: "satelite_spike_status", arguments: {} });
	assert.equal(offline_status.isError, true);
	assert.ok(JSON.parse(offline_status.content[0].text).local.outbox.some(x => x.id === sent_id));
	const queued = { registration: proxy, target: worker, id: NewId(), kind: "task", related_id: null, payload: { prompt: "queued while offline" } };
	await left.bridge.Request("/local/send", queued);
	await Wait(async () => (await left.bridge.Request("/local/status")).outbox.find(x => x.id === queued.id && x.error));
	right = await Start(right_dir);
	await Wait(async () => (await right.bridge.Request("/local/status")).inbox.find(x => x.id === queued.id));
	await Wait(async () => (await left.bridge.Request("/local/status")).outbox.find(x => x.id === queued.id && x.accepted));
	const replacement = { ...worker, instance_id: NewId() };
	await right.bridge.Request("/local/activate", replacement);
	await assert.rejects(right.bridge.Request("/local/claim", worker), /not activated/);
	assert.equal(await right.bridge.Request("/local/claim", replacement), null);
	await assert.rejects(peer_request("/peer/messages", { ...delivery.message, id: NewId() }), /not activated/);

	// No certificate, the wrong server trust anchor, and forged local registrations fail closed.
	await assert.rejects(TlsRequest(peer_url + "/peer/status", undefined, undefined, right_cert));
	await assert.rejects(TlsRequest(peer_url + "/peer/status", left_cert, left_key, left_cert));
	await assert.rejects(left.bridge.Request("/local/send", { ...queued, id: NewId(), registration: worker }), /not activated/);

	const initial_count = (await right.bridge.Request("/local/status")).inbox.length;
	for (let count = initial_count; count !== 256; ++count)
		await peer_request("/peer/messages", { ...delivery.message, id: NewId(), target: replacement });

	assert.equal((await right.bridge.Request("/local/status")).inbox.length, 256);
	await assert.rejects(peer_request("/peer/messages", { ...delivery.message, id: NewId(), target: replacement }), /inbox full/);

	// An in-memory mutation whose durable write fails must not be acknowledged on a subsequent request.
	await mkdir(path.join(left_dir, "journal.json.tmp"));
	const failed_id = NewId();
	await assert.rejects(left.bridge.Request("/local/send", { ...queued, id: failed_id }));
	await Wait(async () => left.child.exitCode !== null);
	await rm(path.join(left_dir, "journal.json.tmp"), { recursive: true });
	left = await Start(left_dir);
	assert.equal((await left.bridge.Request("/local/status")).outbox.some(x => x.id === failed_id), false);
});
