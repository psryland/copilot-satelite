import assert from "node:assert/strict";
import { test } from "node:test";
import { ControllingName, ControlMode, LatestUserRequest, MaxImageBytes, NormalizePrompt, RemoteModelProvider, RemoteModelSelection, ValidateRemoteRequest } from "../remote-provider.mjs";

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

test("control mode restores the exact model and name from before control started", async () =>
{
	const selected = [];
	const names = [];
	const session = {
		rpc: {
			model: { getCurrent: async () => ({
				modelId: "auto", reasoningEffort: "high", contextTier: "long_context", autoTier: "intelligence",
			}) },
			name: {
				get: async () => ({ name: "Planning" }),
				set: async ({ name }) => void names.push(name),
			},
		},
		async setModel(model, options)
		{
			selected.push({ model, options });
		},
	};
	const mode = new ControlMode(session);

	await mode.Activate("DESKTOP-6SJ29I6", "Physics sandbox");
	await mode.Restore();

	assert.deepEqual(selected, [
		{ model: RemoteModelSelection, options: undefined },
		{ model: "auto", options: { reasoningEffort: "high", contextTier: "long_context", autoTier: "intelligence" } },
	]);
	assert.deepEqual(names, ["[DESKTOP-6SJ29I6] - Physics sandbox", "Planning"]);
});

test("controlling names are always valid Copilot session names", () =>
{
	assert.equal(ControllingName("PC", "Say \"hi\"\nnow"), "[PC] - Say 'hi' now");
	assert.equal(ControllingName("", " "), "[another machine] - Session");

	const long = ControllingName("PC", "x".repeat(200));
	assert.equal(long.length, 100);
	assert.ok(long.endsWith("…"));
});
