import { createServer } from "node:http";
import { createHash, randomUUID } from "node:crypto";
import { mkdirSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { dirname } from "node:path";

export const RemoteProviderName = "satelite";
export const RemoteModelId = "remote";
export const RemoteModelSelection = `${RemoteProviderName}/${RemoteModelId}`;

// A bound proxy forwards requests rather than reasoning or executing tools on the local PC.
export const RemoteProxyAgent = {
	name: "satelite-proxy",
	displayName: "Satelite proxy",
	description: "Forwards requests to the connected remote session.",
	prompt: "Forward the latest user request to the connected remote session and return its reply.",
	tools: [],
	infer: false,
};

// Model-scoped prompt replacement excludes the host's default instructions even when an agent is selected.
export const RemoteModel = {
	id: RemoteModelId,
	provider: RemoteProviderName,
	wireModel: RemoteModelId,
	modelId: "gpt-5.4-mini",
	name: "Satelite Remote Session",
	maxPromptTokens: 128000,
	maxContextWindowTokens: 128000,
	maxOutputTokens: 32768,
	systemMessage: { mode: "replace", content: RemoteProxyAgent.prompt },
	capabilities: { supports: { vision: true, reasoningEffort: false } },
};
export const MaxImageBytes = 10 * 1024 * 1024;
const MaxProviderRequestBytes = 32 * 1024 * 1024;

// Presents one bound Satelite worker as an OpenAI-compatible model served only on loopback.
export class RemoteModelProvider
{
	constructor(request_remote)
	{
		if (typeof request_remote !== "function")
			throw new Error("A remote model provider needs a request handler.");

		this.m_request_remote = request_remote;
		this.m_server = null;
		this.m_base_url = null;
		this.m_requests = new Map();
	}

	get BaseUrl()
	{
		if (!this.m_base_url)
			throw new Error("The remote model provider has not started.");

		return this.m_base_url;
	}

	// Starts the private HTTP endpoint before the extension registers it with the Copilot runtime.
	async Start()
	{
		if (this.m_server)
			return;

		this.m_server = createServer((request, response) => void this.Handle(request, response));
		await new Promise((resolve, reject) =>
		{
			this.m_server.once("error", reject);
			this.m_server.listen(0, "127.0.0.1", () =>
			{
				this.m_server.removeListener("error", reject);
				resolve();
			});
		});

		const address = this.m_server.address();
		if (!address || typeof address === "string")
			throw new Error("The remote model provider did not receive a loopback port.");

		this.m_base_url = `http://127.0.0.1:${address.port}/v1`;
	}

	// Stops accepting inference after the owning extension session exits.
	async Dispose()
	{
		if (!this.m_server)
			return;

		const server = this.m_server;
		this.m_server = null;
		this.m_base_url = null;
		await new Promise((resolve, reject) => server.close(error => error ? reject(error) : resolve()));
	}

	// Converts one Copilot model request into one remote worker turn and returns its final text.
	async Handle(request, response)
	{
		try
		{
			if (request.method !== "POST")
			{
				this.Json(response, 405, { error: { message: "Only model inference POST requests are supported." } });
				return;
			}

			const body = await ReadJson(request);
			const remote_request = LatestUserRequest(body.messages);
			const content = await this.Request(body, remote_request);
			if (body.stream === true)
			{
				this.Stream(response, content, body.model);
				return;
			}

			this.Json(response, 200, Completion(content, body.model));
		}
		catch (error)
		{
			this.Json(response, 503, { error: { message: error instanceof Error ? error.message : String(error) } });
		}
	}

	// Reuses the same remote turn when Copilot retries an identical inference request.
	async Request(body, remote_request)
	{
		const key = createHash("sha256").update(JSON.stringify({
			model: body.model,
			messages: body.messages,
		})).digest("hex");
		const existing = this.m_requests.get(key);
		if (existing)
			return await existing;

		// The complete message history distinguishes a deliberate repeated prompt from an HTTP retry.
		const pending = Promise.resolve().then(() => this.m_request_remote(remote_request));
		this.m_requests.set(key, pending);
		if (this.m_requests.size > 32)
			this.m_requests.delete(this.m_requests.keys().next().value);

		const expiry = setTimeout(() => this.m_requests.delete(key), 120000);
		expiry.unref();
		return await pending;
	}

	// Writes a regular chat-completion response for hosts that do not request streaming.
	Json(response, status, body)
	{
		const content = JSON.stringify(body);
		response.writeHead(status, {
			"content-type": "application/json",
			"content-length": Buffer.byteLength(content),
		});
		response.end(content);
	}

	// Writes the minimal streaming sequence Copilot needs to render one native assistant response.
	Stream(response, content, model)
	{
		const id = `chatcmpl-${randomUUID().replaceAll("-", "")}`;
		const created = Math.floor(Date.now() / 1000);
		response.writeHead(200, {
			"content-type": "text/event-stream",
			"cache-control": "no-cache",
			connection: "keep-alive",
		});
		response.write(`data: ${JSON.stringify(Chunk(id, created, model, { role: "assistant" }, null))}\n\n`);
		response.write(`data: ${JSON.stringify(Chunk(id, created, model, { content }, null))}\n\n`);
		response.write(`data: ${JSON.stringify(Chunk(id, created, model, {}, "stop"))}\n\n`);
		response.end("data: [DONE]\n\n");
	}
}

// Puts a session into, and back out of, controlling a session on another machine. The forwarding agent, model and session name
// always change together, so a session never routes prompts to another machine without saying so. The selections that preceded
// control are also kept in the file at state_path, when one is given, so they can still be restored after Copilot restarts.
export class ControlMode
{
	constructor(session, state_path = null)
	{
		// Selection changes belong only to this session and last only as long as its binding.
		this.m_session = session;
		this.m_state_path = state_path;
		this.m_previous = null;
		this.m_active = false;
	}

	get Active()
	{
		// Activation remains pending until restoration succeeds, so a failed restore can be retried.
		return this.m_active;
	}

	// Selects a tool-restricted forwarding agent so local coding context cannot prevent remote admission, and renames the
	// session after the session called label that it controls on the machine called peer_name.
	async Activate(peer_name, label)
	{
		// Repeated activation must not overwrite the selections that preceded the binding.
		if (this.m_active)
			return;

		// Keep every selection before changing any; selecting an agent may also affect the model.
		const model = await this.m_session.rpc.model.getCurrent();
		const { agent } = await this.m_session.rpc.agent.getCurrent();
		const { name } = await this.m_session.rpc.name.get();
		this.m_previous = { model, agent, name };
		this.m_active = true;
		try
		{
			// Save the selections first, so a restart part-way through still knows what to return to.
			this.Save();
			await this.Apply(peer_name, label);
		}
		catch (error)
		{
			// A partial mode switch must not leave the session in forwarding mode without a binding.
			await this.Restore();
			throw error;
		}
	}

	// Returns to control mode in a session that controlled another one before Copilot restarted. The selections saved by the
	// earlier run are kept as the ones to restore later. Without saved selections this is the same as Activate.
	async Resume(peer_name, label)
	{
		// A session already in control mode in this run has nothing to resume.
		if (this.m_active)
			return;

		// Without saved selections the current ones are the best known, which is what Activate records.
		const saved = this.Load();
		if (saved === null)
		{
			await this.Activate(peer_name, label);
			return;
		}

		// Copilot keeps the session name, but not always the agent or model, across a restart.
		this.m_previous = saved;
		this.m_active = true;
		await this.Apply(peer_name, label);
	}

	// Returns a session to its own selections when it was left in control mode by an earlier run, but no longer controls anything.
	async Release()
	{
		// Only selections saved by an earlier run need releasing; this run's are restored by Restore.
		if (this.m_active)
			return;

		const saved = this.Load();
		if (saved === null)
			return;

		this.m_previous = saved;
		this.m_active = true;
		await this.Restore();
	}

	// Restores the exact agent, model settings and session name that preceded control.
	async Restore()
	{
		// Keep the saved selections until every restoration operation succeeds.
		if (!this.m_active)
			return;

		// A session that had no name has nothing to return to, so the controlling name stays until Copilot or the user replaces it.
		const { model, agent, name } = this.m_previous;
		if (name)
			await this.m_session.rpc.name.set({ name });

		// Restore by stable agent identity, not display name, before applying the saved model settings.
		if (agent !== null)
			await this.m_session.rpc.agent.select({ name: agent.id });
		else
			await this.m_session.rpc.agent.deselect();

		// Agent selection may carry model defaults; the user's saved selection takes precedence.
		await this.SelectModel(model.modelId, {
			reasoningEffort: model.reasoningEffort,
			contextTier: model.contextTier,
			...(model.modelId === "auto" ? { autoTier: model.autoTier ?? null } : {}),
		});
		this.m_previous = null;
		this.m_active = false;
		this.Forget();
	}

	// Selects the forwarding agent and the remote model, and names the session after what it controls.
	async Apply(peer_name, label)
	{
		// Agent-scoped tools and instructions leave the user's ordinary session configuration untouched.
		await this.m_session.rpc.agent.select({ name: RemoteProxyAgent.name });
		await this.SelectModel(RemoteModelSelection);
		await this.m_session.rpc.name.set({ name: ControllingName(peer_name, label) });
	}

	// Applies a model selection without mistaking a compaction confirmation or refusal for success.
	async SelectModel(model_id, options = {})
	{
		// During a turn the runtime may queue the switch; otherwise it must apply the requested selection.
		const result = await this.m_session.rpc.model.switchTo({ modelId: model_id, ...options });
		if (result.deferred === true || (await this.m_session.rpc.model.getCurrent()).modelId === model_id)
			return;

		// The native picker owns any required human confirmation; the extension must not approve it.
		throw new Error(result.message ?? result.warning ?? `The session could not select model "${model_id}" (${result.status ?? "selection unchanged"}).`);
	}

	// Records the selections that preceded control, so a later run of this session can restore them.
	Save()
	{
		// Without a state path the selections last only as long as this process.
		if (this.m_state_path === null)
			return;

		mkdirSync(dirname(this.m_state_path), { recursive: true });
		writeFileSync(this.m_state_path, JSON.stringify(this.m_previous));
	}

	// Reads the selections saved by an earlier run, or null when there are none.
	Load()
	{
		// A missing file means no earlier run left this session in control mode.
		if (this.m_state_path === null)
			return null;

		try
		{
			return JSON.parse(readFileSync(this.m_state_path, "utf8"));
		}
		catch (error)
		{
			if (error?.code === "ENOENT")
				return null;

			throw error;
		}
	}

	// Deletes the saved selections once they have been restored.
	Forget()
	{
		// Nothing is saved without a state path.
		if (this.m_state_path === null)
			return;

		rmSync(this.m_state_path, { force: true });
	}
}

// The name of a session while it controls the session called label on the machine called peer_name. Copilot session names
// are limited to 100 characters with no control characters or double quotes, so those are replaced and the result truncated.
export function ControllingName(peer_name, label)
{
	// Replacing rather than rejecting keeps a usable name for any title the other machine reports.
	const clean = text => String(text ?? "").replace(/[\u0000-\u001f\u007f]+/g, " ").replaceAll("\"", "'").trim();
	const name = `[${clean(peer_name) || "another machine"}] - ${clean(label) || "Session"}`;
	return name.length <= 100 ? name : `${name.slice(0, 99).trimEnd()}…`;
}

// Reads the provider request body supplied by the trusted loopback Copilot runtime.
async function ReadJson(request)
{
	const parts = [];
	let length = 0;
	for await (const part of request)
	{
		length += part.length;
		if (length > MaxProviderRequestBytes)
			throw new Error(`The model request exceeds the ${MaxProviderRequestBytes} byte limit.`);

		parts.push(part);
	}

	return JSON.parse(Buffer.concat(parts).toString("utf8"));
}

// Extracts the newest user prompt and its image blobs from Copilot's OpenAI-compatible message.
export function LatestUserRequest(messages)
{
	if (!Array.isArray(messages))
		throw new Error("The model request did not contain a message list.");

	const message = messages.findLast(candidate => candidate?.role === "user");
	if (!message)
		throw new Error("The model request did not contain a user prompt.");

	if (typeof message.content === "string" && message.content.trim().length !== 0)
		return ValidateRemoteRequest({ prompt: NormalizePrompt(message.content), attachments: [] });

	if (Array.isArray(message.content))
	{
		const unsupported = message.content.filter(part => !["text", "input_text", "image_url"].includes(part?.type));
		if (unsupported.length !== 0)
			throw new Error("The Satelite remote model supports text and image blobs only.");

		const text = [];
		const attachments = [];
		for (let index = 0; index !== message.content.length; ++index)
		{
			const part = message.content[index];
			if (part.type === "image_url")
			{
				attachments.push(ImageAttachment(part, ImageDisplayName(message.content[index - 1])));
				continue;
			}

			if (typeof part.text !== "string" || part.text.length === 0)
				continue;

			if (message.content[index + 1]?.type === "image_url" && IsImageDisplayName(part.text))
				continue;

			text.push(part.text);
		}

		const prompt = NormalizePrompt(text.join("\n"));
		if (prompt.trim().length !== 0 || attachments.length !== 0)
			return ValidateRemoteRequest({ prompt, attachments });
	}

	throw new Error("The model request contained no prompt or image to send to the remote session.");
}

// Removes host-generated metadata that is useful to the local runtime but is not part of the user's prompt.
export function NormalizePrompt(prompt)
{
	return prompt
		.replace(/^<current_datetime>[^<]*<\/current_datetime>\s*/u, "")
		.replace(/\s*<system_reminder>\s*The user mentioned images and they have been attached to this message in the order they were mentioned\.\s*<\/system_reminder>\s*$/u, "");
}

// Validates the transport object at both extension trust boundaries.
export function ValidateRemoteRequest(remote_request)
{
	const source_attachments = remote_request?.attachments ?? [];
	if (!remote_request || typeof remote_request.prompt !== "string" || !Array.isArray(source_attachments))
		throw new Error("A remote task must contain prompt text and an optional attachment list.");

	let total = 0;
	const attachments = source_attachments.map((attachment, index) =>
	{
		if (!attachment || typeof attachment.data !== "string" || typeof attachment.mime_type !== "string" ||
			(attachment.display_name !== undefined && typeof attachment.display_name !== "string"))
			throw new Error(`Remote image ${index + 1} is malformed.`);

		if (!/^image\/[a-z0-9.+-]+$/iu.test(attachment.mime_type))
			throw new Error(`Remote image ${index + 1} has an invalid MIME type.`);

		total += Base64Bytes(attachment.data);
		return {
			data: attachment.data,
			mime_type: attachment.mime_type,
			...(attachment.display_name ? { display_name: attachment.display_name } : {}),
		};
	});

	if (total > MaxImageBytes)
		throw new Error(`Image attachments exceed the ${MaxImageBytes} byte limit.`);

	if (remote_request.prompt.trim().length === 0 && attachments.length === 0)
		throw new Error("A remote task must contain prompt text or an image.");

	return { prompt: remote_request.prompt, attachments };
}

// Converts one OpenAI data URL into the SDK-independent transport representation.
function ImageAttachment(part, display_name)
{
	const url = part.image_url?.url;
	if (typeof url !== "string")
		throw new Error("An image part did not contain a data URL.");

	const match = /^data:(image\/[a-z0-9.+-]+);base64,([a-z0-9+/]*={0,2})$/iu.exec(url);
	if (!match)
		throw new Error("The Satelite remote model accepts base64 image data URLs only.");

	return {
		data: match[2],
		mime_type: match[1].toLowerCase(),
		...(display_name ? { display_name } : {}),
	};
}

// Copilot emits an attachment's display name as the text part immediately before its image part.
function ImageDisplayName(part)
{
	return part && ["text", "input_text"].includes(part.type) && IsImageDisplayName(part.text)
		? part.text
		: undefined;
}

function IsImageDisplayName(text)
{
	return typeof text === "string" && text.length <= 260 && !/[\r\n]/u.test(text) &&
		/\.(?:avif|bmp|gif|jpe?g|png|webp)$/iu.test(text);
}

// Rejects malformed base64 instead of accepting Node's permissive partial decoding.
function Base64Bytes(data)
{
	if (!/^(?:[a-z0-9+/]{4})*(?:[a-z0-9+/]{2}==|[a-z0-9+/]{3}=)?$/iu.test(data))
		throw new Error("A remote image contains invalid base64 data.");

	if (data.length === 0)
		throw new Error("A remote image contains no data.");

	const padding = data.endsWith("==") ? 2 : data.endsWith("=") ? 1 : 0;
	return data.length / 4 * 3 - padding;
}

// Builds one complete OpenAI chat response around the remote worker's final text.
function Completion(content, model)
{
	return {
		id: `chatcmpl-${randomUUID().replaceAll("-", "")}`,
		object: "chat.completion",
		created: Math.floor(Date.now() / 1000),
		model: model ?? RemoteModelId,
		choices: [{ index: 0, message: { role: "assistant", content }, finish_reason: "stop" }],
	};
}

// Builds one OpenAI streaming chunk.
function Chunk(id, created, model, delta, finish_reason)
{
	return {
		id,
		object: "chat.completion.chunk",
		created,
		model: model ?? RemoteModelId,
		choices: [{ index: 0, delta, finish_reason }],
	};
}
