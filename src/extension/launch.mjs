// Lists repositories and creates sessions through the Copilot app's own tools, which a session can run directly
// without a model turn. The tools reply with text written for a model, so the parsing here is deliberately tolerant.
import { Identify } from "./identity.mjs";

// The text of a tool result, which the host may return as a plain string or as a result object.
export function ResultText(result)
{
	// A failed tool reports its reason in the same text field a successful one uses for its answer.
	if (typeof result === "string")
		return result;

	const text = result?.textResultForLlm ?? result?.content ?? result?.text ?? "";
	if (result?.resultType && result.resultType !== "success")
		throw new Error(text || `The Copilot app's tool failed (${result.resultType}).`);

	return typeof text === "string" ? text : JSON.stringify(text);
}

// Reads a model-facing list result, either a JSON array or an object holding that array.
function ParseList(text, name)
{
	// Read the JSON from the first bracket on, since the sentence before it is not part of the data.
	const start = text.search(/[[{]/);
	if (start < 0)
		throw new Error(`The Copilot app did not return a ${name} list.`);

	const data = JSON.parse(text.slice(start));
	const arrays = Array.isArray(data) ? [data] : Object.values(data).filter(Array.isArray);
	const items = arrays.length === 1 ? arrays[0] : null;
	if (!items)
		throw new Error(`The Copilot app did not return a ${name} list.`);

	return items;
}

// The repositories in the text of a 'list_repositories' result.
export function ParseRepositories(text)
{
	// Only what a person needs to choose, and what a session is created from, crosses to the other machine.
	return ParseList(text, "repository")
		.filter(item => typeof item?.id === "string" && item.id.length !== 0)
		.map(item => ({ id: item.id, name: item.name ?? item.id, repository: item.github_repo ?? null }));
}

// The new session's identifier in the text of a 'create_session' result. A code session's text says "(id: ...)"
// and a chat's says "(session_id: ...)".
export function ParseSessionId(text)
{
	// The identifier is a GUID, which nothing else in the text resembles.
	const match = /\((?:session_)?id: ([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})\)/i.exec(text);
	if (!match)
		throw new Error(`The Copilot app did not say which session it created: ${text}`);

	return match[1];
}

// The 'create_session' arguments for a request from the bridge. A request with no project creates a chat, which
// needs no repository. Either way the session is independent of the one creating it, and starts in interactive mode.
export function CreateSessionArguments(request)
{
	// Fields common to both kinds of session. Without a model, the new session uses the Copilot app's default.
	const common = {
		name: request.name,
		coordinate_with_creator: false,
		detached: true,
		kickoff: { prompt: request.prompt, mode: "interactive", ...(request.model ? { model: request.model } : {}) },
	};

	// A code session uses the repository's own checkout rather than a new worktree.
	if (request.project_id)
		return { ...common, project_id: request.project_id, workspace_type: "branch" };

	return { ...common, session_kind: "chat" };
}

// Runs one of the Copilot app's tools from 'session' and returns its result text.
async function Execute(session, name, args)
{
	// The tool runs with the session's permissions, exactly as if the session's model had called it.
	return ResultText(await session.rpc.tools.execute({ name, arguments: args }));
}

// Starts Satelite only for interactive desktop sessions, not workflow or headless background runs.
export async function StartDesktopSession(session, start)
{
	// An unlisted runtime is not a desktop session, even when another desktop session is open.
	const items = ParseList(await Execute(session, "list_sessions_and_chats", {}), "desktop session");
	const listed = items.some(item => item?.id === session.sessionId && (item.type === "session" || item.type === "chat"));
	if (!listed)
	{
		await session.log("Satelite is inactive: this is a background run, not a session listed in the Copilot desktop app.");
		return;
	}

	// The app also lists workflow runs as chats. Its session details distinguish them from interactive chats.
	const details = JSON.parse(await Execute(session, "get_session", { project_session_id: session.sessionId }));
	if (details?.id !== session.sessionId || typeof details.session_type !== "string")
		throw new Error("The Copilot app did not identify this session's type.");

	switch (details.session_type)
	{
		case "branch":
		case "worktree":
		case "folder":
		case "general_chat":
		{
			// These are the app's interactive project sessions and ordinary chats.
			break;
		}
		case "workflow":
		{
			// Workflow chats cannot create the interactive local chats used as controllers.
			await session.log("Satelite is inactive: this is a workflow run, not an interactive Copilot session.");
			return;
		}
		default:
		{
			// My Copilot is identified by the app's explicit flag rather than its display name.
			if (details.is_my_copilot !== true)
				throw new Error(`Satelite does not support this Copilot session type: ${details.session_type}.`);

			break;
		}
	}

	// Register the provider and bridge only after the app has classified the caller.
	await start();
}

// The repositories configured in the Copilot app on this machine.
export async function ListRepositories(session)
{
	return ParseRepositories(await Execute(session, "list_repositories", {}));
}

// Returns the protocol session IDs of the app's complete inventory, including sessions whose runtimes are stopped.
export async function ListSessionIds(session)
{
	// A malformed or ambiguous listing is not evidence that a session has been removed.
	const items = ParseList(await Execute(session, "list_sessions_and_chats", {}), "desktop session");
	if (items.some(item => typeof item?.id !== "string" || item.id.length === 0))
		throw new Error("The Copilot app returned a desktop session without an identifier.");

	return items.map(item => Identify(item.id));
}

// Creates a session for the bridge's request and returns its host session identifier.
export async function SpawnSession(session, request)
{
	return ParseSessionId(await Execute(session, "create_session", CreateSessionArguments(request)));
}

// The models a person can choose for a new session, from a session's model list. Models disabled by policy cannot run,
// and Satelite's own forwarding model only makes sense in a session that controls another machine.
export function SelectableModels(list, excluded_provider)
{
	// Keep the list's order, which puts the preferred default first.
	return (list ?? [])
		.filter(model => typeof model?.id === "string" && model.id.length !== 0)
		.filter(model => model.policy?.state === undefined || model.policy.state === "enabled")
		.filter(model => !model.id.startsWith(`${excluded_provider}/`))
		.map(model => ({ id: model.id, name: typeof model.name === "string" && model.name.length !== 0 ? model.name : model.id }));
}

// The models available to new sessions on this machine, as seen by 'session'.
export async function ListModels(session, excluded_provider)
{
	// Ask through the session so the list reflects its own account and providers.
	const result = await session.rpc.model.list({});
	return SelectableModels(result?.list, excluded_provider);
}

// Archives the session with host session identifier 'id'. The Copilot app only allows this for sessions the calling session created.
export async function ArchiveSession(session, id)
{
	await Execute(session, "archive_session", { id });
}
