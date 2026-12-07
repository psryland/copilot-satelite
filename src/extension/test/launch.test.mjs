import assert from "node:assert/strict";
import { test } from "node:test";
import { CreateSessionArguments, ListSessionIds, ParseRepositories, ParseSessionId, ResultText, SelectableModels, StartDesktopSession } from "../launch.mjs";
import { Identify } from "../identity.mjs";

test("interactive desktop project sessions and general chats can start Satelite", async () =>
{
	// The app's detailed session type, not its broad list category, identifies an interactive caller.
	for (const session_type of ["branch", "worktree", "folder", "general_chat"])
	{
		// Exercise the same app calls used during extension startup.
		let started = 0;
		const session = {
			sessionId: "desktop-id",
			rpc: { tools: { execute: async request =>
			{
				// Project sessions and ordinary chats share a listing with non-interactive workflows.
				if (request.name === "list_sessions_and_chats")
					return `Found 1 item(s):\n${JSON.stringify([{ type: session_type === "general_chat" ? "chat" : "session", id: "desktop-id" }])}`;

				assert.deepEqual(request, { name: "get_session", arguments: { project_session_id: "desktop-id" } });
				return JSON.stringify({ id: "desktop-id", session_type });
			} } },
			log: async () => assert.fail("A desktop session must not be reported inactive."),
		};
		await StartDesktopSession(session, async () => { ++started; });
		assert.equal(started, 1);
	}
});

test("a workflow listed as a chat cannot register with the tray or become its session creator", async () =>
{
	// Workflow monitor chats are listed in the app but cannot create controller chats.
	const messages = [];
	const session = {
		sessionId: "workflow-id",
		rpc: { tools: { execute: async request =>
		{
			// Preserve the misleading broad category from the live failure.
			if (request.name === "list_sessions_and_chats")
				return JSON.stringify([{ type: "chat", id: "workflow-id" }]);

			assert.deepEqual(request, { name: "get_session", arguments: { project_session_id: "workflow-id" } });
			return JSON.stringify({ id: "workflow-id", session_type: "workflow", is_my_copilot: false });
		} } },
		log: async message => messages.push(message),
	};
	await StartDesktopSession(session, async () => assert.fail("A workflow must not start the model provider or bridge."));
	assert.match(messages[0], /Satelite is inactive.*workflow run/);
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

test("failed or unidentified session details cannot permit Satelite registration", async () =>
{
	// A failed metadata query must not restore the old assumption that every listed chat is interactive.
	for (const result of [
		{ resultType: "failure", textResultForLlm: "The Copilot app is unavailable." },
		JSON.stringify({ id: "other-id", session_type: "general_chat" }),
		JSON.stringify({ id: "desktop-id" }),
		JSON.stringify({ id: "desktop-id", session_type: "unknown" }),
	])
	{
		// Return a valid listing before the unusable detailed response.
		const session = {
			sessionId: "desktop-id",
			rpc: { tools: { execute: async request => request.name === "list_sessions_and_chats" ? JSON.stringify([{ id: "desktop-id", type: "chat" }]) : result } },
			log: async () => assert.fail("A metadata failure must be reported."),
		};
		await assert.rejects(StartDesktopSession(session, async () => assert.fail("An unverified caller must not register.")), /unavailable|did not identify|does not support/);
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

test("the app session inventory includes stopped runtimes and rejects incomplete listings", async () =>
{
	// Presence in the app, not an active bridge connection, determines whether a session still exists.
	const items = [{ id: "reader", type: "session" }, { id: "stopped-worker", type: "chat" }];
	const session = { rpc: { tools: { execute: async () => `Found 2 item(s):\n${JSON.stringify(items)}` } } };
	assert.deepEqual(await ListSessionIds(session), items.map(item => Identify(item.id)));

	// An ambiguous wrapper, missing identity, malformed response, or tool failure cannot revoke grants.
	for (const result of [
		JSON.stringify({ sessions: [items[0]], chats: [items[1]] }),
		JSON.stringify([{ id: "reader" }, { type: "chat" }]),
		"App unavailable.",
		{ resultType: "failure", textResultForLlm: "App unavailable." },
	])
	{
		// Preserve the failure instead of returning a success-shaped empty inventory.
		session.rpc.tools.execute = async () => result;
		await assert.rejects(ListSessionIds(session), /did not return|without an identifier|unavailable/);
	}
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
