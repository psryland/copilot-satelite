import assert from "node:assert/strict";
import { test } from "node:test";
import { CreateSessionArguments, ParseRepositories, ParseSessionId, ResultText, SelectableModels, StartDesktopSession } from "../launch.mjs";

test("desktop project sessions and chats can start Satelite", async () =>
{
	// Both desktop session kinds can create the local chat used to control a remote session.
	for (const type of ["session", "chat"])
	{
		let started = 0;
		const session = {
			sessionId: "desktop-id",
			rpc: { tools: { execute: async request =>
			{
				assert.deepEqual(request, { name: "list_sessions_and_chats", arguments: {} });
				return `Found 1 item(s):\n${JSON.stringify([{ type, id: "desktop-id" }])}`;
			} } },
			log: async () => assert.fail("A desktop session must not be reported inactive."),
		};
		await StartDesktopSession(session, async () => { ++started; });
		assert.equal(started, 1);
	}
});

test("a headless run cannot register with the tray or become its session creator", async () =>
{
	// Another desktop session being listed does not make this background run eligible.
	const messages = [];
	const session = {
		sessionId: "background-id",
		rpc: { tools: { execute: async () => JSON.stringify([
			{ type: "session", id: "other-id" },
			{ type: "background", id: "background-id" },
		]) } },
		log: async message => messages.push(message),
	};
	await StartDesktopSession(session, async () => assert.fail("A headless run must not start the model provider or bridge."));
	assert.match(messages[0], /Satelite is inactive.*background run/);
});

test("an unavailable desktop session list fails before Satelite starts", async () =>
{
	// A failed or malformed app response must not be treated as permission to register.
	for (const result of [
		{ resultType: "failure", textResultForLlm: "The Copilot app is unavailable." },
		{ resultType: "success", textResultForLlm: "No session list returned." },
	])
	{
		const session = {
			sessionId: "desktop-id",
			rpc: { tools: { execute: async () => result } },
			log: async () => assert.fail("An app failure must be reported, not classified as a background run."),
		};
		await assert.rejects(StartDesktopSession(session, async () => assert.fail("An unverified session must not register.")), /unavailable|did not return a desktop session list/);
	}
});

test("selectable models keep the list's order and drop disabled and forwarding models", () =>
{
	const list = [
		{ id: "m1", name: "Model One" },
		{ id: "m2", name: "Model Two", policy: { state: "disabled" } },
		{ id: "satelite/remote", name: "Satelite Remote Session" },
		{ id: "m3", policy: { state: "enabled" } },
		{ name: "no id" },
	];
	assert.deepEqual(SelectableModels(list, "satelite"), [{ id: "m1", name: "Model One" }, { id: "m3", name: "m3" }]);
});

test("a tool result's text is read from either shape, and a failed tool throws its reason", () =>
{
	assert.equal(ResultText("plain"), "plain");
	assert.equal(ResultText({ resultType: "success", textResultForLlm: "answer" }), "answer");
	assert.throws(() => ResultText({ resultType: "denied", textResultForLlm: "Permission denied" }), /Permission denied/);
});

test("repositories are read from the JSON after the model-facing sentence", () =>
{
	// The list may be bare or held in an object.
	const expected = [{ id: "p1", name: "Physics", repository: "me/physics" }, { id: "p2", name: "p2", repository: null }];
	const items = [{ id: "p1", name: "Physics", github_repo: "me/physics", main_repo_path: "C:\\x" }, { id: "p2" }, { name: "no id" }];
	assert.deepEqual(ParseRepositories(`Here are your repositories: ${JSON.stringify(items)}`), expected);
	assert.deepEqual(ParseRepositories(`Found:\n${JSON.stringify({ repositories: items })}`), expected);
	assert.throws(() => ParseRepositories("No repositories."), /did not return a repository list/);
});

test("the created session's identifier is read from either form of the result", () =>
{
	const id = "96780253-2ee7-40ff-b0ab-b6b5dc32966d";
	assert.equal(ParseSessionId(`Created session "Work" (id: ${id}).`), id);
	assert.equal(ParseSessionId(`Created chat "Work" (session_id: ${id}).`), id);
	assert.throws(() => ParseSessionId("Created a session."), /did not say which session/);
});

test("a request with a repository makes a branch session, and one without makes a chat", () =>
{
	const code = CreateSessionArguments({ project_id: "p1", name: "Work", prompt: "Go" });
	assert.equal(code.project_id, "p1");
	assert.equal(code.workspace_type, "branch");
	assert.equal(code.session_kind, undefined);
	assert.deepEqual(code.kickoff, { prompt: "Go", mode: "interactive" });

	// A chosen model starts the new session on that model.
	const chosen = CreateSessionArguments({ project_id: null, name: "Work", prompt: "Go", model: "m1" });
	assert.deepEqual(chosen.kickoff, { prompt: "Go", mode: "interactive", model: "m1" });

	const chat = CreateSessionArguments({ project_id: null, name: "Work", prompt: "Go" });
	assert.equal(chat.session_kind, "chat");
	assert.equal(chat.project_id, undefined);
	assert.equal(chat.detached, true);
});
