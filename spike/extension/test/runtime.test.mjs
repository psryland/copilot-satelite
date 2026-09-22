import test from "node:test";
import assert from "node:assert/strict";
import { RelayRuntime } from "../runtime.mjs";
import { DecisionArguments, MirrorForm, RequestHash } from "../decisions.mjs";
import { NewId } from "../bridge-client.mjs";

// SDK doubles exercise routing invariants without launching an agent or granting a real permission.
function Fixture(role = "worker")
{
	const operations = [];
	const logs = [];
	const calls = [];
	const session = {
		capabilities: { ui: { elicitation: true } },
		send: async options =>
		{
			calls.push(options);
			return "sdk-user-id";
		},
		log: async (...args) =>
		{
			logs.push(args);
		},
		ui: { elicitation: async () => ({ action: "cancel" }) },
		rpc: { ui: {}, permissions: {} },
	};
	const bridge = {
		Save: async (_name, value) =>
		{
			operations.push(structuredClone(value));
		},
		Evidence: async () => {},
		Request: async () => null,
	};
	const registration = { session_id: "worker", instance_id: NewId() };
	const runtime = new RelayRuntime(session, bridge, registration, role);
	runtime.m_active = true;
	const message = {
		id: NewId(), kind: role === "worker" ? "task" : "reply", target: registration,
		source: { session_id: "proxy", instance_id: NewId() },
		related_id: null, payload: { prompt: "Reply with TEST only." },
	};
	return { runtime, session, bridge, message, operations, logs, calls };
}

test("only correlated root output is exported; idle is not task completion", async () =>
{
	const f = Fixture();
	await f.runtime.Handle(f.message);
	assert.equal(f.calls[0].mode, "enqueue");
	assert.equal(f.calls[0].agentMode, undefined);
	const count = f.runtime.m_operations.length;
	for (const event of [
		{ id: "local", type: "assistant.message", data: { originatingMessageId: "unrelated", content: "private" } },
		{ id: "child", agentId: "child", type: "assistant.message", data: { originatingMessageId: "sdk-user-id", content: "child" } },
		{ id: "idle", type: "session.idle", data: {} },
	])
		await f.runtime.OnEvent(event);

	assert.equal(f.runtime.m_operations.length, count);
	const reply = { id: "reply", type: "assistant.message", data: {
		originatingMessageId: "sdk-user-id", messageId: "assistant", turnId: "turn", content: "TEST", reasoningText: "not exported",
	} };
	await f.runtime.OnEvent(reply);
	await f.runtime.OnEvent(reply);
	const emitted = f.runtime.m_operations.at(-1).body;
	assert.equal(emitted.kind, "reply");
	assert.equal(emitted.related_id, f.message.id);
	assert.deepEqual(emitted.payload, { prompt: "TEST", sdk_message_id: "assistant" });
	assert.equal(f.runtime.m_operations.length, count + 1);
});

test("SDK send failure is admission-unknown, never a retry or generic failure", async () =>
{
	const f = Fixture();
	f.session.send = async () => { throw new Error("connection lost after possible admission"); };
	await assert.rejects(f.runtime.Handle(f.message), /connection lost/);
	assert.deepEqual(f.runtime.m_operations.map(x => x.body.state), ["admission_unknown"]);
	assert.equal(f.runtime.m_tasks.size, 0);
});

test("proxy output is never automatically relayed back", async () =>
{
	const f = Fixture("proxy");
	await f.runtime.Handle(f.message);
	await f.runtime.OnEvent({ id: "reply", type: "assistant.message", data: { originatingMessageId: "sdk-user-id", content: "no echo" } });
	assert.equal(f.runtime.m_operations.length, 1);
});

test("events emitted before SDK admission acknowledgement retain their origin", async () =>
{
	const f = Fixture();
	f.session.send = async () =>
	{
		void f.runtime.Schedule(() => f.runtime.OnEvent({
			id: "early", type: "assistant.message", data: { originatingMessageId: "sdk-user-id", content: "early reply" },
		}));
		return "sdk-user-id";
	};
	await f.runtime.Schedule(() => f.runtime.Handle(f.message));
	await f.runtime.m_tail;
	assert.equal(f.runtime.m_operations.at(-1).body.payload.prompt, "early reply");
});

test("unattributed questions stay local and produce visible evidence", async () =>
{
	const f = Fixture();
	await f.runtime.OnEvent({ id: "q", type: "user_input.requested", data: { requestId: "native", question: "private?" } });
	assert.equal(f.runtime.m_operations.length, 0);
	assert.match(f.logs[0][0], /uncorrelated/);
});

test("native resolution invalidates an open proxy mirror without sending a decision", async () =>
{
	const f = Fixture("proxy");
	let finish_ui;
	f.session.ui.elicitation = () => new Promise(resolve => { finish_ui = resolve; });
	const cancellations = [];
	f.session.rpc.ui.handlePendingElicitation = async args => { cancellations.push(args); return { success: true }; };
	const data = { requestId: "native", question: "Choose", choices: ["A", "B"], allowFreeform: false };
	const request = { ...f.message, id: NewId(), kind: "request", related_id: NewId(),
		payload: { type: "user_input.requested", data, hash: RequestHash("user_input.requested", data) } };
	await f.runtime.Handle(request);
	await f.runtime.OnEvent({ id: "mirror-event", type: "elicitation.requested",
		data: { requestId: "proxy-ui-id", message: "[Satelite mirror native]\nChoose" } });
	await f.runtime.Handle({ ...request, id: NewId(), kind: "resolution", payload: { request_id: "native", reason: "worker_runtime_completed" } });
	finish_ui({ action: "accept", content: { answer: "B" } });
	await new Promise(resolve => setImmediate(resolve));
	await f.runtime.m_tail;
	assert.equal(cancellations[0].requestId, "proxy-ui-id");
	assert.equal(f.runtime.m_operations.filter(x => x.body.kind === "decision").length, 0);
});

test("a mirror that was never observed locally cannot be withdrawn, but a late answer is still discarded", async () =>
{
	const f = Fixture("proxy");
	let finish_ui;
	f.session.ui.elicitation = () => new Promise(resolve => { finish_ui = resolve; });
	const cancellations = [];
	f.session.rpc.ui.handlePendingElicitation = async args => { cancellations.push(args); return { success: true }; };
	const data = { requestId: "native", question: "Choose", choices: ["A", "B"], allowFreeform: false };
	const request = { ...f.message, id: NewId(), kind: "request", related_id: NewId(),
		payload: { type: "user_input.requested", data, hash: RequestHash("user_input.requested", data) } };
	await f.runtime.Handle(request);

	// No elicitation.requested event arrives, so the runtime never learns the local request ID.
	await f.runtime.Handle({ ...request, id: NewId(), kind: "resolution", payload: { request_id: "native", reason: "worker_runtime_completed" } });
	finish_ui({ action: "accept", content: { answer: "B" } });
	await new Promise(resolve => setImmediate(resolve));
	await f.runtime.m_tail;
	assert.equal(cancellations.length, 0);
	assert.equal(f.runtime.m_operations.filter(x => x.body.kind === "decision").length, 0);
	assert.ok(f.logs.some(x => /could not be withdrawn/.test(x[0])));
});

test("the worker honors the runtime's already-resolved outcome without retrying", async () =>
{
	const f = Fixture();
	let attempts = 0;
	f.session.rpc.permissions.handlePendingPermissionRequest = async () => { ++attempts; return { success: false }; };
	const data = { requestId: "permission", permissionRequest: { kind: "shell", fullCommandText: "echo safe" } };
	const type = "permission.requested";
	const hash = RequestHash(type, data);
	f.runtime.m_requests.set(data.requestId, { type, data, hash, task: f.message });
	await f.runtime.Handle({ ...f.message, id: NewId(), kind: "decision", related_id: f.message.id,
		payload: { request_id: data.requestId, hash, ui_result: { action: "accept", content: { decision: "approve-once" } } } });
	assert.equal(attempts, 1);
	assert.equal(f.runtime.m_operations.find(x => x.body.kind === "resolution").body.payload.accepted, false);
	assert.equal(f.runtime.m_requests.size, 0);
});

test("decision mapping rejects scope escalation, invalid choices, and URL authentication", () =>
{
	assert.throws(() => DecisionArguments("permission.requested", { requestId: "p" },
		{ action: "accept", content: { decision: "approve-permanently" } }), /scope/);
	assert.throws(() => DecisionArguments("user_input.requested", { requestId: "q", choices: ["A"] },
		{ action: "accept", content: { answer: "B" } }), /native question/);
	assert.throws(() => DecisionArguments("exit_plan_mode.requested", { requestId: "p", actions: ["interactive"] },
		{ action: "accept", content: { decision: "approve", action: "autopilot" } }), /offered actions/);
	assert.throws(() => MirrorForm("elicitation.requested", { mode: "url" }), /authentication/);
	assert.throws(() => DecisionArguments("permission.requested", {}, { action: "cancel" }), /dismissed/);
});

test("failed extension persistence stops further SDK work", async () =>
{
	const f = Fixture();
	f.bridge.Save = async () => { throw new Error("disk full"); };
	await assert.rejects(f.runtime.Schedule(() => f.runtime.Queue("/local/send", {})), /disk full/);
	await assert.rejects(f.runtime.Schedule(() => f.runtime.Handle(f.message)), /journal failed/);
	assert.equal(f.calls.length, 0);
});

test("an intervening local turn cannot inherit a remote task's approval context", async () =>
{
	const f = Fixture();
	await f.runtime.Handle(f.message);
	await f.runtime.OnEvent({ id: "remote-turn", type: "assistant.turn_start", data: { turnId: "remote" } });
	await f.runtime.OnEvent({ id: "remote-message", type: "assistant.message",
		data: { originatingMessageId: "sdk-user-id", turnId: "remote", content: "" } });
	await f.runtime.OnEvent({ id: "local-turn", type: "assistant.turn_start", data: { turnId: "local" } });
	await f.runtime.OnEvent({ id: "local-plan", type: "exit_plan_mode.requested",
		data: { requestId: "private-plan", actions: ["interactive"], summary: "not remote", planContent: "private" } });
	assert.equal(f.runtime.m_operations.filter(x => x.body.kind === "request").length, 0);
});

test("shutdown stops the session lease and never claims more work", async () =>
{
	const f = Fixture();
	let requests = 0;
	f.bridge.Request = async () => { ++requests; };
	await f.runtime.OnEvent({ id: "shutdown", type: "session.shutdown", data: {} });
	await f.runtime.Tick();
	assert.equal(requests, 0);
});

test("unavailable proxy UI is a failed request rather than a handled success", async () =>
{
	const f = Fixture("proxy");
	f.session.capabilities.ui.elicitation = false;
	const data = { requestId: "q", question: "Choose" };
	const message = { ...f.message, kind: "request", related_id: NewId(),
		payload: { type: "user_input.requested", data, hash: RequestHash("user_input.requested", data) } };
	await f.runtime.Handle(message);
	await new Promise(resolve => setImmediate(resolve));
	await f.runtime.m_tail;
	const outcomes = f.runtime.m_operations.filter(x => x.route === "/local/complete");
	assert.equal(outcomes.length, 1);
	assert.equal(outcomes[0].body.state, "failed");
});
