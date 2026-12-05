import assert from "node:assert/strict";
import { existsSync, mkdtempSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { pathToFileURL } from "node:url";
import { ControllingName, LatestUserRequest, MaxImageBytes, NormalizePrompt, RemoteModel, RemoteModelProvider, RemoteModelSelection, RemoteProxyAgent, ControlMode, ValidateRemoteRequest } from "../remote-provider.mjs";

test("the provider forwards only the latest user text and returns a native assistant completion", async () =>
{
	const prompts = [];
	const provider = new RemoteModelProvider(async remote_request =>
	{
		prompts.push(remote_request);
		return "Remote result";
	});
	await provider.Start();

	try
	{
		const response = await fetch(`${provider.BaseUrl}/chat/completions`, {
			method: "POST",
			headers: { "content-type": "application/json" },
			body: JSON.stringify({
				model: "remote",
				messages: [
					{ role: "system", content: "local agent instructions" },
					{ role: "user", content: "old prompt" },
					{ role: "assistant", content: "old answer" },
					{ role: "user", content: "profile the application" },
				],
			}),
		});
		const body = await response.json();

		assert.deepEqual(prompts, [{ prompt: "profile the application", attachments: [] }]);
		assert.equal(body.choices[0].message.role, "assistant");
		assert.equal(body.choices[0].message.content, "Remote result");
		assert.equal(body.choices[0].finish_reason, "stop");
	}
	finally
	{
		await provider.Dispose();
	}
});

test("streaming responses contain the remote result and a terminal stop", async () =>
{
	const provider = new RemoteModelProvider(async () => "Remote stream");
	await provider.Start();

	try
	{
		const response = await fetch(`${provider.BaseUrl}/chat/completions`, {
			method: "POST",
			headers: { "content-type": "application/json" },
			body: JSON.stringify({
				model: "remote",
				stream: true,
				messages: [{ role: "user", content: "run it remotely" }],
			}),
		});
		const body = await response.text();

		assert.match(body, /Remote stream/);
		assert.match(body, /"finish_reason":"stop"/);
		assert.match(body, /data: \[DONE\]/);
	}
	finally
	{
		await provider.Dispose();
	}
});

test("image data URLs become validated remote blob attachments", () =>
{
	const request = LatestUserRequest([{
		role: "user",
		content: [
			{ type: "text", text: "<current_datetime>2026-09-23T23:13:52+12:00</current_datetime>\n\ninspect this\n\n<system_reminder>\nThe user mentioned images and they have been attached to this message in the order they were mentioned.\n</system_reminder>" },
			{ type: "text", text: "pixel.png" },
			{ type: "image_url", image_url: { url: "data:image/png;base64,AA==" } },
		],
	}]);

	assert.deepEqual(request, {
		prompt: "inspect this",
		attachments: [{ data: "AA==", mime_type: "image/png", display_name: "pixel.png" }],
	});
});

test("unsupported attachment parts are refused rather than silently omitted", () =>
{
	assert.throws(() => LatestUserRequest([{
		role: "user",
		content: [
			{ type: "text", text: "inspect this" },
			{ type: "file", file: { name: "notes.txt" } },
		],
	}]), /text and image blobs only/);
});

test("image attachments have a ten MiB decoded limit", () =>
{
	const data = Buffer.alloc(MaxImageBytes + 1).toString("base64");
	assert.throws(() => ValidateRemoteRequest({
		prompt: "inspect this",
		attachments: [{ data, mime_type: "image/png" }],
	}), /exceed/);
});

test("empty image attachments are refused", () =>
{
	assert.throws(() => ValidateRemoteRequest({
		prompt: "inspect this",
		attachments: [{ data: "", mime_type: "image/png" }],
	}), /no data/);
});

test("host datetime metadata is not forwarded as part of the remote task", () =>
{
	assert.equal(
		NormalizePrompt("<current_datetime>2026-09-23T20:11:39+12:00</current_datetime>\n\nprofile the application"),
		"profile the application");
});

test("Copilot retries reuse the same remote turn", async () =>
{
	let requests = 0;
	const provider = new RemoteModelProvider(async () =>
	{
		++requests;
		return "one result";
	});
	await provider.Start();

	try
	{
		const request = {
			method: "POST",
			headers: { "content-type": "application/json" },
			body: JSON.stringify({
				model: "remote",
				messages: [{ role: "user", content: "profile it" }],
			}),
		};
		const first = await fetch(`${provider.BaseUrl}/chat/completions`, request);
		const second = await fetch(`${provider.BaseUrl}/chat/completions`, request);

		assert.equal((await first.json()).choices[0].message.content, "one result");
		assert.equal((await second.json()).choices[0].message.content, "one result");
		assert.equal(requests, 1);
	}
	finally
	{
		await provider.Dispose();
	}
});

// Default-agent sessions regain their normal tools, exact model settings and name after control ends.
test("control mode restores the default agent, exact model and name selected before control", async () =>
{
	// Record selection order because selecting an agent can also change the model.
	const selected = [];
	let current_model = {
		modelId: "auto", reasoningEffort: "high", contextTier: "long_context", autoTier: "intelligence",
	};
	const session = {
		rpc: {
			model: {
				getCurrent: async () => current_model,
				switchTo: async ({ modelId, ...options }) =>
				{
					// Observe the same committed model snapshot the native runtime exposes.
					selected.push({ model: modelId, options });
					current_model = { modelId };
					return { modelId };
				},
			},
			agent: {
				getCurrent: async () => ({ agent: null }),
				select: async ({ name }) => selected.push({ agent: name }),
				deselect: async () => selected.push({ agent: null }),
			},
			name: {
				get: async () => ({ name: "Planning" }),
				set: async ({ name }) => selected.push({ name }),
			},
		},
	};
	const mode = new ControlMode(session);

	// Repeated activation must not replace the original selection with the proxy itself.
	await mode.Activate("DESKTOP-6SJ29I6", "Physics sandbox");
	await mode.Activate("DESKTOP-6SJ29I6", "Physics sandbox");
	await mode.Restore();

	// The agent restricts context only during control; no session-wide tool filter is changed.
	assert.deepEqual(selected, [
		{ agent: RemoteProxyAgent.name },
		{ model: RemoteModelSelection, options: {} },
		{ name: "[DESKTOP-6SJ29I6] - Physics sandbox" },
		{ name: "Planning" },
		{ agent: null },
		{ model: "auto", options: { reasoningEffort: "high", contextTier: "long_context", autoTier: "intelligence" } },
	]);
	assert.equal(mode.Active, false);
});

// A fake session whose selections are recorded in order. Its model and name start as the given values.
function RecordingSession(selected, model, name)
{
	// Each switch commits immediately, as the native runtime reports outside a turn.
	let current_model = model;
	return {
		rpc: {
			model: {
				getCurrent: async () => current_model,
				switchTo: async ({ modelId, ...options }) =>
				{
					selected.push({ model: modelId, options });
					current_model = { modelId };
					return { modelId };
				},
			},
			agent: {
				getCurrent: async () => ({ agent: null }),
				select: async ({ name }) => selected.push({ agent: name }),
				deselect: async () => selected.push({ agent: null }),
			},
			name: {
				get: async () => ({ name }),
				set: async ({ name }) => selected.push({ name }),
			},
		},
	};
}

test("control mode restores the selections from before control after the session restarts", async () =>
{
	// Each run of the session has its own control mode, sharing only the state file.
	const state_path = join(mkdtempSync(join(tmpdir(), "satelite-")), "sessions", "s.json");
	await new ControlMode(RecordingSession([], { modelId: "gpt-5" }, "Planning"), state_path).Activate("DESKTOP", "Sandbox");

	// The restarted run is already in remote mode, so its current selections must not become the ones restored.
	const selected = [];
	const mode = new ControlMode(RecordingSession(selected, { modelId: RemoteModelSelection }, "[DESKTOP] - Sandbox"), state_path);
	await mode.Resume("DESKTOP", "Sandbox");
	await mode.Restore();

	assert.deepEqual(selected, [
		{ agent: RemoteProxyAgent.name },
		{ model: RemoteModelSelection, options: {} },
		{ name: "[DESKTOP] - Sandbox" },
		{ name: "Planning" },
		{ agent: null },
		{ model: "gpt-5", options: { reasoningEffort: undefined, contextTier: undefined } },
	]);
	assert.equal(existsSync(state_path), false);
});

test("a session left in control mode by an earlier run returns to its own selections once it controls nothing", async () =>
{
	// An earlier run activated control and then ended without restoring.
	const state_path = join(mkdtempSync(join(tmpdir(), "satelite-")), "s.json");
	await new ControlMode(RecordingSession([], { modelId: "gpt-5" }, "Planning"), state_path).Activate("DESKTOP", "Sandbox");

	const selected = [];
	await new ControlMode(RecordingSession(selected, { modelId: RemoteModelSelection }, "[DESKTOP] - Sandbox"), state_path).Release();

	assert.deepEqual(selected, [
		{ name: "Planning" },
		{ agent: null },
		{ model: "gpt-5", options: { reasoningEffort: undefined, contextTier: undefined } },
	]);
	assert.equal(existsSync(state_path), false);
});

test("controlling names are always valid Copilot session names", () =>
{
	assert.equal(ControllingName("PC", "Say \"hi\"\nnow"), "[PC] - Say 'hi' now");
	assert.equal(ControllingName("", " "), "[another machine] - Session");

	const long = ControllingName("PC", "x".repeat(200));
	assert.equal(long.length, 100);
	assert.ok(long.endsWith("…"));
});

// Failed mode changes must restore a selected custom agent without confusing its name and stable identity.
test("a failed remote model selection restores the previous custom agent", async () =>
{
	// Make only the remote selection fail, leaving the rollback operations observable.
	const selected = [];
	const session = {
		rpc: {
			model: {
				getCurrent: async () => ({ modelId: "original" }),
				switchTo: async ({ modelId }) =>
				{
					// A provider switch can fail after the forwarding agent has already been selected.
					if (modelId === RemoteModelSelection)
						throw new Error("model unavailable");

					selected.push({ model: modelId });
					return { modelId };
				},
			},
			agent: {
				getCurrent: async () => ({ agent: { id: "plugin:original", name: "original" } }),
				select: async ({ name }) => selected.push({ agent: name }),
			},
			name: { get: async () => ({ name: null }), set: async () => {} },
		},
	};
	const mode = new ControlMode(session);

	// Report the failure only after normal local operation has been restored.
	await assert.rejects(mode.Activate(), /model unavailable/);
	assert.deepEqual(selected, [
		{ agent: RemoteProxyAgent.name },
		{ agent: "plugin:original" },
		{ model: "original" },
	]);
	assert.equal(mode.Active, false);
});

// A model-switch confirmation is not an applied change, and must leave the saved selections available.
test("remote mode reports a refused restoration and permits retry", async () =>
{
	// Start with an ordinary model and simulate a runtime that later asks the human to confirm restoration.
	let current_model = "original";
	let refuse_restore = true;
	const session = {
		rpc: {
			agent: {
				getCurrent: async () => ({ agent: null }),
				select: async () => {},
				deselect: async () => {},
			},
			name: { get: async () => ({ name: null }), set: async () => {} },
			model: {
				getCurrent: async () => ({ modelId: current_model }),
				switchTo: async ({ modelId }) =>
				{
					// Only the restore requires confirmation; the initial binding still succeeds.
					if (modelId === "original" && refuse_restore)
						return { status: "confirmation_required", modelId: current_model, message: "Compaction needs confirmation." };

					current_model = modelId;
					return { modelId };
				},
			},
		},
	};
	const mode = new ControlMode(session);
	await mode.Activate();

	// Refusal must remain visible and retryable instead of discarding the original mode.
	await assert.rejects(mode.Restore(), /Compaction needs confirmation/);
	assert.equal(mode.Active, true);
	refuse_restore = false;
	await mode.Restore();
	assert.equal(current_model, "original");
	assert.equal(mode.Active, false);
});

// An installed SDK and runtime exercise the context check that runs before the forwarding endpoint is called.
test("proxy mode forwards with oversized local context and restores normal context afterwards", {
	skip: !process.env.SATELITE_TEST_SDK || !process.env.SATELITE_TEST_CLI,
}, async () =>
{
	// Only the explicitly selected local SDK and CLI participate; no real inference service is contacted.
	const { CopilotClient, RuntimeConnection } = await import(pathToFileURL(process.env.SATELITE_TEST_SDK));
	let forwarded_body;
	const provider = new RemoteModelProvider(async () => "Remote echo successful");
	const request = provider.Request.bind(provider);
	provider.Request = async (body, remote_request) =>
	{
		// Record the actual runtime payload, not a reconstruction of its context calculation.
		forwarded_body = body;
		return await request(body, remote_request);
	};
	const client = new CopilotClient({
		mode: "coding-agent",
		runtime: RuntimeConnection.forSpawnedStdio({ path: process.env.SATELITE_TEST_CLI }),
	});
	let session;

	// Both local sources exceed the proxy's unchanged allowance when they are not excluded.
	await provider.Start();
	try
	{
		// Use a second loopback model to observe restoration without a network or paid model call.
		await client.start();
		session = await client.createSession({
			model: "satelite/local",
			inference: {
				providers: [{ name: "satelite", type: "openai", wireApi: "completions", baseUrl: provider.BaseUrl }],
				models: [RemoteModel, {
					...RemoteModel,
					id: "local",
					wireModel: "local",
					maxPromptTokens: RemoteModel.maxPromptTokens * 10,
					maxContextWindowTokens: RemoteModel.maxContextWindowTokens * 10,
					systemMessage: undefined,
				}],
			},
			agents: { definitions: [RemoteProxyAgent] },
			systemMessage: { mode: "replace", content: "LOCAL_ONLY ".repeat(RemoteModel.maxContextWindowTokens) },
			tools: {
				definitions: [{
					name: "local_only_tool",
					description: "LOCAL_TOOL ".repeat(RemoteModel.maxContextWindowTokens),
					parameters: { type: "object", properties: {} },
					handler: async () =>
					{
						// No local tool is part of forwarding a prompt.
						assert.fail("A local tool was executed.");
					},
				}],
			},
		});
		const mode = new ControlMode(session);

		// Real inference admission must reach the forwarding endpoint without either local context source.
		await mode.Activate();
		const result = await session.sendAndWait({ prompt: "Echo test" }, 30000);
		assert.equal(result?.data.content, "Remote echo successful");
		assert.ok(!JSON.stringify(forwarded_body.messages).includes("LOCAL_ONLY"));
		assert.ok(!JSON.stringify(forwarded_body.tools).includes("local_only_tool"));

		// Restoration must reinstate the original context rather than globally disabling it.
		await mode.Restore();
		assert.equal((await session.rpc.agent.getCurrent()).agent, null);
		assert.equal((await session.rpc.model.getCurrent()).modelId, "satelite/local");
		await session.sendAndWait({ prompt: "Local context check" }, 30000);
		assert.ok(JSON.stringify(forwarded_body.messages).includes("LOCAL_ONLY"));
		assert.ok(JSON.stringify(forwarded_body.tools).includes("local_only_tool"));
	}
	finally
	{
		// The check owns its runtime and loopback endpoint, not an interactive Copilot session.
		await session?.disconnect();
		await client.stop();
		await provider.Dispose();
	}
});
