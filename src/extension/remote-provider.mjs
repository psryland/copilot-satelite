import { createServer } from "node:http";
import { createHash, randomUUID } from "node:crypto";

export const RemoteProviderName = "satelite";
export const RemoteModelId = "remote";
export const RemoteModelSelection = `${RemoteProviderName}/${RemoteModelId}`;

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
			const prompt = NormalizePrompt(LatestUserText(body.messages));
			const content = await this.Request(body, prompt);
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
	async Request(body, prompt)
	{
		const key = createHash("sha256").update(JSON.stringify({
			model: body.model,
			messages: body.messages,
		})).digest("hex");
		const existing = this.m_requests.get(key);
		if (existing)
			return await existing;

		// The complete message history distinguishes a deliberate repeated prompt from an HTTP retry.
		const pending = Promise.resolve().then(() => this.m_request_remote(prompt));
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

// Saves and restores the user's selected model around a remote binding.
export class RemoteModelMode
{
	constructor(session)
	{
		this.m_session = session;
		this.m_previous = null;
		this.m_active = false;
	}

	get Active()
	{
		return this.m_active;
	}

	// Selects the Satelite provider for the next turn while retaining the exact prior model settings.
	async Activate()
	{
		if (this.m_active)
			return;

		this.m_previous = await this.m_session.rpc.model.getCurrent();
		await this.m_session.setModel(RemoteModelSelection);
		this.m_active = true;
	}

	// Restores the model that was active before the remote session was connected.
	async Restore()
	{
		if (!this.m_active)
			return;

		const previous = this.m_previous;
		this.m_previous = null;
		this.m_active = false;
		if (!previous?.modelId)
			return;

		await this.m_session.setModel(previous.modelId, {
			reasoningEffort: previous.reasoningEffort,
			contextTier: previous.contextTier,
			...(previous.modelId === "auto" ? { autoTier: previous.autoTier ?? null } : {}),
		});
	}
}

// Reads the provider request body supplied by the trusted loopback Copilot runtime.
async function ReadJson(request)
{
	const parts = [];
	for await (const part of request)
		parts.push(part);

	return JSON.parse(Buffer.concat(parts).toString("utf8"));
}

// Extracts the newest text-only user message; images and other content wait for the attachment milestone.
export function LatestUserText(messages)
{
	if (!Array.isArray(messages))
		throw new Error("The model request did not contain a message list.");

	const message = messages.findLast(candidate => candidate?.role === "user");
	if (!message)
		throw new Error("The model request did not contain a user prompt.");

	if (typeof message.content === "string" && message.content.trim().length !== 0)
		return message.content;

	if (Array.isArray(message.content))
	{
		const unsupported = message.content.filter(part => !["text", "input_text"].includes(part?.type));
		if (unsupported.length !== 0)
			throw new Error("The Satelite remote model prototype currently supports text prompts only.");

		const text = message.content
			.map(part => part.text)
			.filter(part => typeof part === "string" && part.length !== 0)
			.join("\n");
		if (text.trim().length !== 0)
			return text;
	}

	throw new Error("The model request contained no text to send to the remote session.");
}

// Removes host-generated metadata that is useful to the local runtime but is not part of the user's prompt.
export function NormalizePrompt(prompt)
{
	return prompt.replace(/^<current_datetime>[^<]*<\/current_datetime>\s*/u, "");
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
