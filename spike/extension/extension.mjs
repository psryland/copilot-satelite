import { joinSession } from "@github/copilot-sdk/extension";
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StdioClientTransport } from "@modelcontextprotocol/sdk/client/stdio.js";
import { readFile } from "node:fs/promises";
import { fileURLToPath } from "node:url";
import { z } from "zod";
import { BridgeClient, NewId } from "./bridge-client.mjs";
import { RelayRuntime } from "./runtime.mjs";
import { Tools } from "./tools.mjs";

// This file is inert until installed in an authorized session's extension directory with an explicit configuration.
const config = z.object({
	state_directory: z.string().min(1),
	expected_session_id: z.string().min(1),
	role: z.enum(["proxy", "worker"]),
	node_executable: z.string().min(1),
}).strict().parse(JSON.parse(await readFile(new URL("./config.json", import.meta.url), "utf8")));
let session;
let runtime;
let client;
const tools = Tools.map(tool => ({
	...tool,
	handler: async (args, invocation) =>
	{
		if (!runtime || invocation.sessionId !== config.expected_session_id)
			throw new Error("This spike is restricted to its configured disposable session.");

		if (tool.name === "satelite_spike_activate")
		{
			const accepted = await session.ui.confirm("Activate this disposable session for the pinned Satelite spike peer? This shares task text and permits human decisions from either Copilot UI.");
			if (!accepted)
				return { resultType: "rejected", textResultForLlm: "Spike activation declined." };
		}
		if (tool.name === "satelite_spike_send" && (config.role !== "proxy" || !runtime.m_active))
			throw new Error("Only an activated proxy may originate spike tasks.");

		const result = await client.callTool({ name: tool.name, arguments: args ?? {} });
		if (tool.name === "satelite_spike_activate" && !result.isError)
			runtime.m_active = true;

		return { resultType: result.isError ? "failure" : "success", textResultForLlm: JSON.stringify(result.content) };
	},
}));
session = await joinSession({ tools });
if (session.sessionId !== config.expected_session_id)
	throw new Error(`Spike not activated: owning SDK session ${session.sessionId} does not match the configured session.`);

const bridge = await BridgeClient.Load(config.state_directory);
const registration = { session_id: session.sessionId, instance_id: NewId() };
runtime = new RelayRuntime(session, bridge, registration, config.role);
client = new Client({ name: "copilot-satelite-session", version: "0.1.0" });
await client.connect(new StdioClientTransport({
	command: config.node_executable,
	args: [fileURLToPath(new URL("./mcp-server.mjs", import.meta.url))],
	env: { SATELITE_SPIKE_STATE: config.state_directory, SATELITE_SPIKE_SESSION: registration.session_id, SATELITE_SPIKE_INSTANCE: registration.instance_id },
	stderr: "inherit",
}));
session.on(event =>
{
	void runtime.Schedule(() => runtime.OnEvent(event)).catch(() => {});
});
let ticking = false;
const timer = setInterval(async () =>
{
	if (ticking)
		return;

	ticking = true;
	try
	{
		await runtime.Schedule(() => runtime.Tick());
	}
	catch
	{
		// Schedule reports the error in the owning session; a transient bridge outage is retried without SDK resubmission.
	}
	finally
	{
		ticking = false;
	}
}, 500);
process.once("SIGTERM", async () =>
{
	clearInterval(timer);
	await client.close();
	process.exit(0);
});
await session.log(`Satelite M1 tools ready for ${session.sessionId}; peer sharing remains OFF until explicit activation.`);
