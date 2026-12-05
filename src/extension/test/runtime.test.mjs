import assert from "node:assert/strict";
import { test } from "node:test";
import { MaxOutbox, SessionRuntime } from "../runtime.mjs";
import { RequestHash } from "../decisions.mjs";

const Worker = { session_id: "w".repeat(32), instance_id: "i".repeat(32) };
const Proxy = { session_id: "p".repeat(32), instance_id: "j".repeat(32) };

// Stands in for the local bridge. It records what was submitted and what outcome each delivery was given,
// which is what these tests assert on: the runtime's whole job is deciding those two things.
function FakeBridge({ fail_submit = false, peer_connected = true, binding_state = "active" } = {})
{
	return {
		submitted: [],
		reports: [],
		fail_submit,
		Request(kind, payload)
		{
			if (kind === "status")
			{
				return Promise.resolve({
					machines: [],
					bindings: [{ binding_id: "b".repeat(32), state: binding_state, peer_connected }],
				});
			}

			if (kind === "submit" && this.fail_submit)
				return Promise.reject(new Error("bridge unreachable"));

			this.submitted.push({ kind, payload });
			return Promise.resolve({ message_id: "m".repeat(32), sequence: this.submitted.length - 1 });
		},
		Report(message_id, state, runtime_message_id = null, detail = null)
		{
			this.reports.push({ message_id, state, runtime_message_id, detail });
		},
	};
}

function FakeSession({ send = async () => "runtime-1" } = {})
{
	return {
		logs: [],
		sent: [],
		capabilities: { ui: { elicitation: true } },
		async send(request)
		{
			this.sent.push(request);
			return send(request);
		},
		async log(message, options)
		{
			this.logs.push({ message, level: options?.level ?? "info" });
		},
	};
}

function Bound(role, options)
{
	const bridge = FakeBridge(options);
	const session = FakeSession(options);
	const runtime = new SessionRuntime(session, bridge, role, options?.admission_timeout);
	runtime.Attach("b".repeat(32), role === "worker" ? Proxy : Worker);
	return { bridge, session, runtime };
}

function Envelope(kind, payload, extras = {})
{
	return { message_id: "d".repeat(32), kind, payload, source: Proxy, target: Worker, ...extras };
}

function RemoteRequest(prompt, attachments = [])
{
	return { prompt, attachments };
}

test("a role that was never given a name is refused rather than defaulted", () =>
{
	assert.throws(() => new SessionRuntime(FakeSession(), FakeBridge(), "observer"), /proxy or worker/);
});

test("an unshared session sends nothing", async () =>
{
	const bridge = FakeBridge();
	const runtime = new SessionRuntime(FakeSession(), bridge, "worker");

	await runtime.Send("status", null, { state: "working" });

	assert.equal(bridge.submitted.length, 0);
});

test("an arriving task is given to the runtime and reported with the identifier that correlates its output", async () =>
{
	const { bridge, session, runtime } = Bound("worker");

	await runtime.Deliver("d".repeat(32), Envelope("task", { prompt: "do the thing" }));

	assert.equal(session.sent[0].prompt, "do the thing");
	assert.deepEqual(bridge.reports, [{ message_id: "d".repeat(32), state: "admitted", runtime_message_id: "runtime-1", detail: null }]);
});

// Tray sharing grants worker authority in the bridge without invoking the extension's share tool.
test("the first task from a tray-created share establishes the worker role and binding", async () =>
{
	// The authorized task identifies the only peer this runtime may answer.
	const bridge = FakeBridge();
	const session = FakeSession();
	const runtime = new SessionRuntime(session, bridge);
	await runtime.Deliver("d".repeat(32), Envelope("task", { prompt: "BORIS-123" }, {
		binding_id: "b".repeat(32),
	}));

	assert.equal(runtime.Role, "worker");
	assert.equal(runtime.BindingId, "b".repeat(32));
	assert.equal(session.sent[0].prompt, "BORIS-123");
	assert.equal(bridge.reports[0].state, "admitted");
});

test("a remote image is delivered as an SDK blob attachment", async () =>
{
	const { bridge, session, runtime } = Bound("worker");
	await runtime.Deliver("d".repeat(32), Envelope("task", {
		prompt: "inspect this",
		attachments: [{
			data: "AA==",
			mime_type: "image/png",
			display_name: "pixel.png",
		}],
	}));

	assert.deepEqual(session.sent[0], {
		prompt: "inspect this",
		attachments: [{
			type: "blob",
			data: "AA==",
			mimeType: "image/png",
			displayName: "pixel.png",
		}],
		source: "agent-copilot-satelite",
		mode: "enqueue",
	});
	assert.equal(bridge.submitted.some(x => x.payload.payload.state === "task_admitted"), true);
});

test("an explicit reply fallback remains labelled in the local transcript", async () =>
{
	const { session, runtime } = Bound("proxy");

	await runtime.Deliver("d".repeat(32), Envelope("reply", { prompt: "finished" }, {
		source: Worker, target: Proxy, task_id: "unknown-task",
	}));

	assert.equal(session.sent[0].prompt, "[Satelite reply]\nfinished");
});

// A malformed delivery must not commit an undecided session to a role or binding.
test("an invalid first task is refused without establishing a worker binding", async () =>
{
	// The bridge records a failed delivery while the local role remains undecided.
	const bridge = FakeBridge();
	const runtime = new SessionRuntime(FakeSession(), bridge);
	await assert.rejects(runtime.Deliver("d".repeat(32), Envelope("task", {}, {
		binding_id: "b".repeat(32),
	})), /remote task must contain prompt text/);

	assert.equal(runtime.Role, null);
	assert.equal(runtime.Bound, false);
	assert.equal(bridge.reports[0].state, "failed");
});

// A send that throws may still have been accepted, so calling it a failure would invite a retry that runs the
// same work twice.
test("a task the runtime did not confirm is reported as unknown, never as failed", async () =>
{
	const { bridge, runtime } = Bound("worker", { send: async () => { throw new Error("send blew up"); } });

	await assert.rejects(runtime.Deliver("d".repeat(32), Envelope("task", { prompt: "x" })));

	assert.equal(bridge.reports[0].state, "admission_unknown");
	assert.ok(!bridge.reports.some(x => x.state === "failed" && x.message_id === "d".repeat(32)));
});

test("a session only accepts the kind of work its role is for", async () =>
{
	const { bridge, runtime } = Bound("worker");

	await assert.rejects(runtime.Deliver("d".repeat(32), Envelope("reply", { prompt: "x" })), /Wrong role/);

	assert.equal(bridge.reports[0].state, "failed");
});

test("a reply is only sent for a turn that belongs to shared work", async () =>
{
	const { bridge, runtime } = Bound("worker");
	await runtime.Deliver("d".repeat(32), Envelope("task", { prompt: "shared" }));

	// A turn the bridge never asked for produces nothing, even though the session is shared.
	await runtime.OnEvent({ id: "e1", type: "assistant.message", data: { turnId: "t1", originatingMessageId: "unrelated", content: "private" } });
	await runtime.OnEvent({ id: "e2", type: "assistant.message", data: { turnId: "t2", originatingMessageId: "runtime-1", content: "answer" } });

	const replies = bridge.submitted.filter(x => x.payload.kind === "reply");
	assert.equal(replies.length, 1);
	assert.equal(replies[0].payload.payload.prompt, "answer");
});

test("a provider request resolves when the correlated remote task becomes idle instead of starting a local turn", async () =>
{
	const { bridge, session, runtime } = Bound("proxy");
	const requested = runtime.RequestRemote(RemoteRequest("profile it"));
	await new Promise(resolve => setTimeout(resolve, 0));

	const task = bridge.submitted.find(x => x.payload.kind === "task");
	const task_id = task.payload.message_id;
	assert.match(task_id, /^[0-9a-f]{32}$/);
	assert.deepEqual(task.payload.payload, RemoteRequest("profile it"));

	await runtime.Deliver("r".repeat(32), Envelope("reply", { prompt: "first" }, {
		message_id: "r".repeat(32), source: Worker, target: Proxy, task_id,
	}));
	await runtime.Deliver("s".repeat(32), Envelope("reply", { prompt: "second" }, {
		message_id: "s".repeat(32), source: Worker, target: Proxy, task_id,
	}));
	let completed = false;
	void requested.then(() => completed = true);
	await runtime.Deliver("t".repeat(32), Envelope("status", { state: "turn_ended" }, {
		message_id: "t".repeat(32), source: Worker, target: Proxy, task_id,
	}));
	await new Promise(resolve => setTimeout(resolve, 0));
	assert.equal(completed, false);

	await runtime.Deliver("u".repeat(32), Envelope("status", { state: "task_completed" }, {
		message_id: "u".repeat(32), source: Worker, target: Proxy, task_id,
	}));

	assert.equal(await requested, "first\n\nsecond");
	assert.equal(session.sent.length, 0);
});

test("a provider request is refused before submission when the paired machine is disconnected", async () =>
{
	const { bridge, runtime } = Bound("proxy", { peer_connected: false });

	await assert.rejects(runtime.RequestRemote(RemoteRequest("run it")), /paired machine is not connected/);
	assert.equal(bridge.submitted.some(x => x.kind === "submit"), false);
});

test("a provider request is refused before submission when its binding is no longer active", async () =>
{
	const { bridge, runtime } = Bound("proxy", { binding_state: "revoked" });

	await assert.rejects(runtime.RequestRemote(RemoteRequest("run it")), /binding is no longer active/);
	assert.equal(runtime.Bound, false);
	assert.equal(bridge.submitted.some(x => x.kind === "submit"), false);
});

test("a provider request reports a peer acknowledgement failure instead of waiting forever", async () =>
{
	const { runtime } = Bound("proxy", { fail_submit: true });

	await assert.rejects(runtime.RequestRemote(RemoteRequest("run it")), /bridge unreachable/);
});

test("a provider request fails if the remote Copilot session does not admit it within the bound", async () =>
{
	const { runtime } = Bound("proxy", { admission_timeout: 10 });

	await assert.rejects(runtime.RequestRemote(RemoteRequest("run it")), /did not admit the task/);
});

test("remote admission clears the bound without completing a long-running task", async () =>
{
	const { bridge, runtime } = Bound("proxy", { admission_timeout: 10 });
	const requested = runtime.RequestRemote(RemoteRequest("run it"));
	await new Promise(resolve => setTimeout(resolve, 0));
	const task = bridge.submitted.find(x => x.payload.kind === "task");
	const task_id = task.payload.message_id;
	await runtime.Deliver("a".repeat(32), Envelope("status", { state: "task_admitted" }, {
		message_id: "a".repeat(32), source: Worker, target: Proxy, task_id,
	}));
	await new Promise(resolve => setTimeout(resolve, 20));
	await runtime.Deliver("t".repeat(32), Envelope("status", { state: "task_completed" }, {
		message_id: "t".repeat(32), source: Worker, target: Proxy, task_id,
	}));

	assert.equal(await requested, "");
});

test("a provider task with no assistant text completes successfully with empty content", async () =>
{
	const { bridge, runtime } = Bound("proxy");
	const requested = runtime.RequestRemote(RemoteRequest("run a silent command"));
	await new Promise(resolve => setTimeout(resolve, 0));

	const task = bridge.submitted.find(x => x.payload.kind === "task");
	await runtime.Deliver("t".repeat(32), Envelope("status", { state: "task_completed" }, {
		source: Worker, target: Proxy, task_id: task.payload.message_id,
	}));

	assert.equal(await requested, "");
});

test("a late provider reply is consumed instead of injected as a user message", async () =>
{
	const { bridge, session, runtime } = Bound("proxy");
	const requested = runtime.RequestRemote(RemoteRequest("run it"));
	await new Promise(resolve => setTimeout(resolve, 0));

	const task = bridge.submitted.find(x => x.payload.kind === "task");
	const task_id = task.payload.message_id;
	await runtime.Deliver("t".repeat(32), Envelope("status", { state: "task_completed" }, {
		source: Worker, target: Proxy, task_id,
	}));
	assert.equal(await requested, "");

	await runtime.Deliver("r".repeat(32), Envelope("reply", { prompt: "late result" }, {
		source: Worker, target: Proxy, task_id,
	}));

	assert.equal(session.sent.length, 0);
	assert.equal(bridge.reports.at(-1).state, "handled");
});

test("session idle completes every admitted remote task after the agentic loop finishes", async () =>
{
	// The SDK assigns a distinct user message identifier to every admitted task.
	let runtime_id = 0;
	const { bridge, runtime } = Bound("worker", { send: async () => `runtime-${++runtime_id}` });
	await runtime.Deliver("a".repeat(32), Envelope("task", { prompt: "first" }, {
		message_id: "a".repeat(32), task_id: "a".repeat(32),
	}));
	await runtime.Deliver("b".repeat(32), Envelope("task", { prompt: "second" }, {
		message_id: "b".repeat(32), task_id: "b".repeat(32),
	}));

	await runtime.OnEvent({ id: "e1", type: "assistant.turn_end", data: { turnId: "t1" } });
	assert.equal(bridge.submitted.filter(x => x.payload.payload.state === "task_completed").length, 0);

	await runtime.OnEvent({ id: "e2", type: "session.idle", data: { aborted: false } });
	const completed = bridge.submitted.filter(x => x.payload.payload.state === "task_completed");
	assert.equal(completed.length, 2);
});

// The point of exporting progress at all is that the remote human can see the session is alive. The point of
// exporting only this much is that the work's content stays where it was given.
test("progress carries tool names and a count, and nothing the tool was given or returned", async () =>
{
	const { bridge, runtime } = Bound("worker");
	await runtime.Deliver("d".repeat(32), Envelope("task", { prompt: "shared" }));
	await runtime.OnEvent({ id: "e1", type: "assistant.message", data: { turnId: "t1", originatingMessageId: "runtime-1", content: "" } });

	await runtime.OnEvent({ id: "e2", type: "tool.execution_start", data: { turnId: "t1", toolCallId: "c1", toolName: "grep", arguments: { secret: "value" } } });
	await runtime.OnEvent({ id: "e3", type: "tool.execution_start", data: { turnId: "t1", toolCallId: "c2", toolName: "view", arguments: { path: "C:\\private" } } });

	const progress = bridge.submitted.filter(x => x.payload.payload.state === "working");
	assert.equal(progress.length, 2);
	assert.deepEqual(progress[1].payload.payload, { state: "working", steps: 2, tools: ["grep", "view"] });
	assert.ok(!JSON.stringify(progress).includes("secret"));
	assert.ok(!JSON.stringify(progress).includes("private"));
});

test("an event seen twice is only acted on once", async () =>
{
	const { bridge, runtime } = Bound("worker");
	await runtime.Deliver("d".repeat(32), Envelope("task", { prompt: "shared" }));

	const event = { id: "e1", type: "assistant.message", data: { turnId: "t1", originatingMessageId: "runtime-1", content: "answer" } };
	await runtime.OnEvent(event);
	await runtime.OnEvent(event);

	assert.equal(bridge.submitted.filter(x => x.payload.kind === "reply").length, 1);
});

// A question that cannot be tied to shared work would show a remote human part of a conversation they were
// never given, so it stays local and the human here is told why.
test("a question that cannot be tied to shared work is not exported", async () =>
{
	const { bridge, session, runtime } = Bound("worker");

	await runtime.OnEvent({ id: "e1", type: "user_input.requested", data: { requestId: "r1", question: "Which branch?", toolCallId: "unknown" } });

	assert.equal(bridge.submitted.filter(x => x.payload.kind === "request").length, 0);
	assert.match(session.logs.at(-1).message, /Answer it here/);
});

test("an exported question carries the hash of exactly what was shown", async () =>
{
	const { bridge, runtime } = Bound("worker");
	await runtime.Deliver("d".repeat(32), Envelope("task", { prompt: "shared" }));
	await runtime.OnEvent({ id: "e1", type: "assistant.message", data: { turnId: "t1", originatingMessageId: "runtime-1", content: "" } });
	await runtime.OnEvent({ id: "e2", type: "tool.execution_start", data: { turnId: "t1", toolCallId: "c1", toolName: "edit" } });

	const data = { requestId: "r1", question: "Proceed?", choices: ["yes", "no"], allowFreeform: false, toolCallId: "c1" };
	await runtime.OnEvent({ id: "e3", type: "user_input.requested", data });

	const exported = bridge.submitted.find(x => x.payload.kind === "request");
	assert.equal(exported.payload.payload.hash, RequestHash("user_input.requested", data));
});

// An answer to a question the worker has already resolved, or to a version of it the human did not see, is
// refused here rather than being handed to the runtime.
test("an answer to an unknown or altered question is refused without reaching the runtime", async () =>
{
	const { bridge, session, runtime } = Bound("worker");
	session.rpc = { ui: { handlePendingUserInput: async () => { throw new Error("must not be called"); } } };

	await runtime.Deliver("d".repeat(32), Envelope("decision", { ui_result: { action: "accept", content: { answer: "yes" } } }, {
		task_id: "t".repeat(32), decision: { runtime_request_id: "r1", request_hash: "a".repeat(64) },
	}));

	const status = bridge.submitted.find(x => x.payload.kind === "status");
	assert.equal(status.payload.payload.reason, "stale_or_unknown");
	assert.equal(bridge.reports.at(-1).state, "handled");
});

test("work produced while the bridge is away is kept and sent when it returns", async () =>
{
	const { bridge, runtime } = Bound("worker", { fail_submit: true });

	await assert.rejects(runtime.Send("status", null, { state: "working", steps: 1, tools: [] }));
	assert.equal(bridge.submitted.length, 0);

	bridge.fail_submit = false;
	await runtime.Flush();

	assert.equal(bridge.submitted.length, 1);
	assert.equal(bridge.submitted[0].payload.payload.steps, 1);
});

test("work is kept in the order it was produced", async () =>
{
	const { bridge, runtime } = Bound("worker", { fail_submit: true });

	await assert.rejects(runtime.Send("status", null, { state: "first" }));
	await assert.rejects(runtime.Send("status", null, { state: "second" }));

	bridge.fail_submit = false;
	await runtime.Flush();

	assert.deepEqual(bridge.submitted.map(x => x.payload.payload.state), ["first", "second"]);
});

// Growing without limit would turn a visible outage into a hidden one, so the oldest work is kept and the
// session is told that something new could not be queued.
test("a full outbox refuses new work rather than growing or discarding what is already waiting", async () =>
{
	const { bridge, runtime } = Bound("worker", { fail_submit: true });
	for (let i = 0; i !== MaxOutbox; ++i)
		await assert.rejects(runtime.Send("status", null, { state: `held-${i}` }));

	await assert.rejects(runtime.Send("status", null, { state: "overflow" }), /not queued/);

	bridge.fail_submit = false;
	await runtime.Flush();

	assert.equal(bridge.submitted.length, MaxOutbox);
	assert.equal(bridge.submitted[0].payload.payload.state, "held-0");
});

// The outbox outlives the connection precisely so a reply made during an outage is not lost. Reconnecting is
// what finally sends it.
test("work held during an outage is sent over the replacement connection", async () =>
{
	const { runtime } = Bound("worker", { fail_submit: true });

	await assert.rejects(runtime.Send("reply", null, { prompt: "the build passed" }));

	const replacement = FakeBridge();
	await runtime.Rebind(replacement);

	assert.equal(replacement.submitted.length, 1);
	assert.deepEqual(replacement.submitted[0].payload.payload, { prompt: "the build passed" });
});

test("a shut down session stops sending", async () =>
{
	const { bridge, runtime } = Bound("worker");

	await runtime.OnEvent({ id: "e1", type: "session.shutdown", data: {} });
	await runtime.Send("status", null, { state: "working" });

	assert.equal(bridge.submitted.length, 0);
});

// An undecided session cannot act on a binding unless its first authorized task identifies it as the worker.
test("a session with no role yet accepts neither tasks nor replies", async () =>
{
	const bridge = FakeBridge();
	const runtime = new SessionRuntime(FakeSession(), bridge);
	runtime.Attach("b".repeat(32), Proxy);

	assert.equal(runtime.Role, null);
	await assert.rejects(runtime.Deliver("c".repeat(32), Envelope("task", { prompt: "do it" })), /Wrong role/);
	await assert.rejects(runtime.Deliver("d".repeat(32), Envelope("reply", { prompt: "or this" })), /Wrong role/);
});

test("being offered to a machine makes a session the worker", () =>
{
	const runtime = new SessionRuntime(FakeSession(), FakeBridge());

	runtime.AdoptRole("worker");

	assert.equal(runtime.Role, "worker");
});

// The two roles disagree about which messages the session may act on, so one session cannot be both.
test("a session that already has a role cannot take the other one", () =>
{
	const runtime = new SessionRuntime(FakeSession(), FakeBridge());
	runtime.AdoptRole("worker");

	assert.throws(() => runtime.AdoptRole("proxy"), /already acting as the worker/);
	assert.equal(runtime.Role, "worker");
});

test("adopting the same role twice is not a conflict", () =>
{
	const runtime = new SessionRuntime(FakeSession(), FakeBridge());
	runtime.AdoptRole("proxy");
	runtime.AdoptRole("proxy");

	assert.equal(runtime.Role, "proxy");
});

// A repeated attach is how a caller can safely recover after losing its acknowledgement without creating a
// second conversation or changing the peer under work already in flight.
test("attaching the same binding twice is idempotent", () =>
{
	const runtime = new SessionRuntime(FakeSession(), FakeBridge());
	runtime.Attach("b".repeat(32), Worker, "proxy");
	runtime.Attach("b".repeat(32), Worker, "proxy");

	assert.equal(runtime.Role, "proxy");
	assert.equal(runtime.Bound, true);
});

// Once work has a counterpart, silently replacing it would send later prompts into a different conversation
// while preserving the first one's task maps and human requests.
test("an attached session cannot be redirected to another binding", () =>
{
	const runtime = new SessionRuntime(FakeSession(), FakeBridge());
	runtime.Attach("b".repeat(32), Worker, "proxy");

	assert.throws(() => runtime.Attach("c".repeat(32), Worker, "proxy"), /different shared session/);
	assert.throws(() => runtime.Attach("b".repeat(32), Proxy, "proxy"), /different shared session/);
});

test("attaching commits an undecided session to the requested role", () =>
{
	const runtime = new SessionRuntime(FakeSession(), FakeBridge());

	runtime.Attach("b".repeat(32), Worker, "proxy");

	assert.equal(runtime.Role, "proxy");
});

test("detaching keeps the role but permits a replacement binding", () =>
{
	const runtime = new SessionRuntime(FakeSession(), FakeBridge());
	runtime.Attach("b".repeat(32), Worker, "proxy");

	runtime.Detach();
	assert.equal(runtime.Bound, false);
	assert.equal(runtime.Role, "proxy");

	runtime.Attach("c".repeat(32), Proxy, "proxy");
	assert.equal(runtime.Bound, true);
	assert.equal(runtime.BindingId, "c".repeat(32));
});

test("detaching never carries queued work into a replacement binding", async () =>
{
	const failed = FakeBridge({ fail_submit: true });
	const runtime = new SessionRuntime(FakeSession(), failed, "proxy");
	runtime.Attach("b".repeat(32), Worker);
	await assert.rejects(runtime.Send("task", null, { prompt: "for the old worker" }));

	runtime.Detach();
	runtime.Attach("c".repeat(32), Proxy);
	const replacement = FakeBridge();
	await runtime.Rebind(replacement);

	assert.equal(replacement.submitted.length, 0);
});
