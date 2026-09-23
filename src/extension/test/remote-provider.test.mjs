import assert from "node:assert/strict";
import { test } from "node:test";
import { LatestUserText, NormalizePrompt, RemoteModelMode, RemoteModelProvider, RemoteModelSelection } from "../remote-provider.mjs";

test("the provider forwards only the latest user text and returns a native assistant completion", async () =>
{
	const prompts = [];
	const provider = new RemoteModelProvider(async prompt =>
	{
		prompts.push(prompt);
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

		assert.deepEqual(prompts, ["profile the application"]);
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

test("non-text prompt parts are refused until attachment transport exists", () =>
{
	assert.throws(() => LatestUserText([{
		role: "user",
		content: [
			{ type: "text", text: "inspect this" },
			{ type: "image_url", image_url: { url: "data:image/png;base64,AA==" } },
		],
	}]), /text prompts only/);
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

test("remote mode restores the exact model selected before binding", async () =>
{
	const selected = [];
	const session = {
		rpc: { model: { getCurrent: async () => ({
			modelId: "auto", reasoningEffort: "high", contextTier: "long_context", autoTier: "intelligence",
		}) } },
		async setModel(model, options)
		{
			selected.push({ model, options });
		},
	};
	const mode = new RemoteModelMode(session);

	await mode.Activate();
	await mode.Restore();

	assert.deepEqual(selected, [
		{ model: RemoteModelSelection, options: undefined },
		{ model: "auto", options: { reasoningEffort: "high", contextTier: "long_context", autoTier: "intelligence" } },
	]);
});
