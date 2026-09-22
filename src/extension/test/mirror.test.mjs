import assert from "node:assert/strict";
import { test } from "node:test";
import { SessionRuntime } from "../runtime.mjs";
import { RequestHash } from "../decisions.mjs";

const Worker = { session_id: "w".repeat(32), instance_id: "i".repeat(32) };
const Proxy = { session_id: "p".repeat(32), instance_id: "j".repeat(32) };
const RequestId = "req-1";

function FakeBridge()
{
	return {
		submitted: [],
		reports: [],
		Request(kind, payload)
		{
			this.submitted.push({ kind, payload });
			return Promise.resolve({ message_id: "m".repeat(32) });
		},
		Report(message_id, state, runtime_message_id = null, detail = null)
		{
			this.reports.push({ message_id, state, runtime_message_id, detail });
		},
	};
}

// The proxy's session. The form is deliberately left pending so a test can decide when, or whether, the human
// answers, which is the whole point of the race these guards cover.
function FakeProxySession()
{
	let settle = null;
	const session = {
		logs: [],
		shown: [],
		withdrawn: [],
		capabilities: { ui: { elicitation: true } },
		ui: {
			elicitation(form)
			{
				session.shown.push(form);
				return new Promise(resolve => { settle = resolve; });
			},
		},
		rpc: {
			ui: {
				async handlePendingElicitation(args)
				{
					session.withdrawn.push(args);
					return { success: true };
				},
			},
		},
		async log(message, options)
		{
			session.logs.push({ message, level: options?.level ?? "info" });
		},
		Answer(content)
		{
			settle({ action: "accept", content });
			return Settle();
		},
		Dismiss()
		{
			settle({ action: "cancel" });
			return Settle();
		},
	};
	return session;
}

// Lets the queued work behind a resolved form run before the assertion.
function Settle()
{
	return new Promise(resolve => setTimeout(resolve, 0));
}

function ProxyRuntime()
{
	const bridge = FakeBridge();
	const session = FakeProxySession();
	const runtime = new SessionRuntime(session, bridge, "proxy");
	runtime.Attach("b".repeat(32), Worker);
	return { bridge, session, runtime };
}

const Question = {
	requestId: RequestId, question: "Which branch?", choices: ["main", "dev"], allowFreeform: false,
};

function RequestEnvelope(overrides = {})
{
	const type = "user_input.requested";
	return {
		message_id: "d".repeat(32), kind: "request", source: Worker, target: Proxy, task_id: "t".repeat(32),
		payload: { type, data: Question, hash: RequestHash(type, Question) }, ...overrides,
	};
}

test("only the proxy mirrors the other session's questions", async () =>
{
	const bridge = FakeBridge();
	const runtime = new SessionRuntime(FakeProxySession(), bridge, "worker");
	runtime.Attach("b".repeat(32), Proxy);

	await assert.rejects(runtime.Deliver("d".repeat(32), RequestEnvelope()), /Only the proxy/);
	assert.equal(bridge.reports.at(-1).state, "failed");
});

// The hash is what ties the form to the exact native request. A question altered in transit must not be shown,
// because the human would be answering something other than what the worker's runtime asked.
test("a question that does not match its hash is never shown", async () =>
{
	const { session, runtime } = ProxyRuntime();
	const envelope = RequestEnvelope();
	envelope.payload.data = { ...Question, question: "Delete everything?" };

	await assert.rejects(runtime.Deliver(envelope.message_id, envelope), /does not match the revision/);
	assert.equal(session.shown.length, 0);
});

test("the human's answer is sent back as a proposal, not applied here", async () =>
{
	const { bridge, session, runtime } = ProxyRuntime();

	await runtime.Deliver("d".repeat(32), RequestEnvelope());
	assert.equal(session.shown.length, 1);
	assert.match(session.shown[0].message, /^\[Satelite req-1\]\n/);

	await session.Answer({ answer: "dev" });

	const decision = bridge.submitted.find(x => x.payload.kind === "decision");
	assert.ok(decision, "the answer should have been sent to the other machine");
	assert.equal(decision.payload.decision.runtime_request_id, RequestId);
	assert.equal(decision.payload.decision.request_hash, RequestHash("user_input.requested", Question));

	// Nothing was resolved locally: the worker's runtime is the only thing that can accept this.
	assert.deepEqual(session.withdrawn, []);
	assert.match(session.logs.at(-1).message, /not accepted until/);
});

test("a dismissed form proposes nothing", async () =>
{
	const { bridge, session, runtime } = ProxyRuntime();

	await runtime.Deliver("d".repeat(32), RequestEnvelope());
	await session.Dismiss();

	assert.equal(bridge.submitted.filter(x => x.payload.kind === "decision").length, 0);
});

// The worker's runtime may resolve the request while the form is still open. An answer given afterwards is
// about a question that no longer exists, so sending it would risk answering the next one.
test("an answer given after the worker resolved the request is not sent", async () =>
{
	const { bridge, session, runtime } = ProxyRuntime();

	await runtime.Deliver("d".repeat(32), RequestEnvelope());
	await runtime.Deliver("e".repeat(32), Status("request_resolved", RequestId));
	await session.Answer({ answer: "dev" });

	assert.equal(bridge.submitted.filter(x => x.payload.kind === "decision").length, 0);
});

test("a resolved request takes its form off the screen", async () =>
{
	const { session, runtime } = ProxyRuntime();

	await runtime.Deliver("d".repeat(32), RequestEnvelope());
	await runtime.OnEvent({ id: "e1", type: "elicitation.requested", data: {
		requestId: "local-1", message: `[Satelite ${RequestId}]\nWhich branch?`,
	} });
	await runtime.Deliver("e".repeat(32), Status("request_resolved", RequestId));

	assert.deepEqual(session.withdrawn, [{ requestId: "local-1", result: { action: "cancel" } }]);
});

// The resolution can arrive before the form has appeared, in which case there is nothing to withdraw yet. The
// form must still be retired the moment it shows up.
test("a request resolved before its form appears is withdrawn when it does", async () =>
{
	const { session, runtime } = ProxyRuntime();

	await runtime.Deliver("d".repeat(32), RequestEnvelope());
	await runtime.Deliver("e".repeat(32), Status("request_resolved", RequestId));
	assert.deepEqual(session.withdrawn, []);

	await runtime.OnEvent({ id: "e1", type: "elicitation.requested", data: {
		requestId: "local-2", message: `[Satelite ${RequestId}]\nWhich branch?`,
	} });

	assert.deepEqual(session.withdrawn, [{ requestId: "local-2", result: { action: "cancel" } }]);
});

// Without the form's local identifier it cannot be closed, so the human is told it is inert rather than being
// left to answer something that will be ignored.
test("a form that cannot be closed is announced as inert", async () =>
{
	const { session, runtime } = ProxyRuntime();

	await runtime.Deliver("d".repeat(32), RequestEnvelope());
	await runtime.Deliver("e".repeat(32), Status("request_resolved", RequestId));

	assert.equal(session.withdrawn.length, 0);
	assert.ok(session.logs.some(x => /answered on the other machine.*ignored/s.test(x.message)),
		"the human should be told the form on screen is inert");
});

// Unacknowledged work is replayed after a reconnect. The human must not be asked twice, and the replayed
// delivery must still be settled or the bridge would hold it outstanding forever.
test("the same question delivered twice shows one form and settles both deliveries", async () =>
{
	const { bridge, session, runtime } = ProxyRuntime();

	await runtime.Deliver("d".repeat(32), RequestEnvelope());
	await runtime.Deliver("e".repeat(32), RequestEnvelope({ message_id: "e".repeat(32) }));

	assert.equal(session.shown.length, 1);
	assert.deepEqual(bridge.reports.map(x => x.state), ["handled"]);

	await session.Answer({ answer: "main" });
	assert.deepEqual(bridge.reports.map(x => x.state), ["handled", "handled"]);
});

function Status(state, request_id)
{
	return {
		message_id: "e".repeat(32), kind: "status", source: Worker, target: Proxy,
		payload: { state, request_id, reason: "accepted" },
	};
}
