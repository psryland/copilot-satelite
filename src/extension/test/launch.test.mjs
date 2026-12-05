import assert from "node:assert/strict";
import { test } from "node:test";
import { CreateSessionArguments, ParseRepositories, ParseSessionId, ResultText, SelectableModels } from "../launch.mjs";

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
