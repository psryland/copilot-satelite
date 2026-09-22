import { Server } from "@modelcontextprotocol/sdk/server/index.js";
import { StdioServerTransport } from "@modelcontextprotocol/sdk/server/stdio.js";
import { CallToolRequestSchema, ListToolsRequestSchema } from "@modelcontextprotocol/sdk/types.js";
import { z } from "zod";
import { BridgeClient, NewId } from "./bridge-client.mjs";
import { Tools } from "./tools.mjs";

// This child has no SDK access: it is only an official MCP stdio adapter to the local bridge.
const bridge = await BridgeClient.Load(z.string().min(1).parse(process.env.SATELITE_SPIKE_STATE));
const registration = {
	session_id: z.string().min(1).parse(process.env.SATELITE_SPIKE_SESSION),
	instance_id: z.string().regex(/^[a-f0-9]{32}$/).parse(process.env.SATELITE_SPIKE_INSTANCE),
};
const server = new Server({ name: "copilot-satelite-spike", version: "0.1.0" }, { capabilities: { tools: {} } });
server.setRequestHandler(ListToolsRequestSchema, async () => ({
	tools: Tools.map(tool => ({ name: tool.name, description: tool.description, inputSchema: tool.parameters })),
}));
server.setRequestHandler(CallToolRequestSchema, async request =>
{
	let submission_id;
	try
	{
		let result;
		switch (request.params.name)
		{
			case "satelite_spike_status":
			{
				const local = await bridge.Request("/local/status");
				try
				{
					result = { local, peer: await bridge.Request("/local/peer"), registration };
				}
				catch (error)
				{
					// Preserve local delivery evidence while explicitly reporting the failed peer query.
					return { isError: true, content: [{ type: "text", text: JSON.stringify({
						local, registration, peer_error: error instanceof Error ? error.message : String(error),
					}) }] };
				}
				break;
			}
			case "satelite_spike_activate":
			{
				result = await bridge.Request("/local/activate", registration);
				break;
			}
			case "satelite_spike_send":
			{
				const args = z.object({ prompt: z.string().min(1).max(16000) }).strict().parse(request.params.arguments);
				const peer = await bridge.Request("/local/peer");
				if (!peer.registration || !peer.online)
					throw new Error("Peer session has not been activated or its heartbeat is stale.");

				submission_id = NewId();
				result = await bridge.Request("/local/send", {
					registration, target: peer.registration, id: submission_id, kind: "task", related_id: null,
					payload: { prompt: args.prompt },
				});
				break;
			}
			default:
			{
				throw new Error("Unknown spike tool.");
			}
		}
		return { content: [{ type: "text", text: JSON.stringify(result) }] };
	}
	catch (error)
	{
		const detail = error instanceof Error ? error.message : String(error);
		const ambiguity = submission_id ? ` Submission ${submission_id} may already be recorded. Check status; do not automatically repeat the task.` : "";
		return { isError: true, content: [{ type: "text", text: detail + ambiguity }] };
	}
});
await server.connect(new StdioServerTransport());
