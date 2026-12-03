// The tool surface Satelite exposes to a session's own agent. A session either is controlled from the paired machine or
// controls a session on it, never both. Answering another machine's question is deliberately absent: a human decision is
// never something the model can submit on a human's behalf.
export const Tools = [
	{
		name: "satelite_status",
		description: "Report whether the paired machine is reachable, and whether this session controls a session on it or is controlled from it. Sends nothing.",
		parameters: { type: "object", properties: {}, additionalProperties: false },
	},
	{
		name: "satelite_allow_control",
		description: "Ask the human to let a Copilot session on the paired machine control this session, so that session can send this one work.",
		parameters: {
			type: "object",
			properties: { label: { type: "string", minLength: 1, maxLength: 200 } },
			required: ["label"],
			additionalProperties: false,
		},
	},
	{
		name: "satelite_controllable",
		description: "List the sessions on the paired machine that this machine is currently allowed to control. Sends nothing and takes no control.",
		parameters: { type: "object", properties: {}, additionalProperties: false },
	},
	{
		name: "satelite_take_control",
		description: "Ask the human to make this session control one session on the paired machine. This session is renamed to show which machine and session it controls.",
		parameters: {
			type: "object",
			properties: { share_id: { type: "string", pattern: "^[0-9a-f]{32}$" } },
			required: ["share_id"],
			additionalProperties: false,
		},
	},
	{
		name: "satelite_send",
		description: "Send a task or follow-up to the session this session controls on the paired machine. Acceptance is not completion.",
		parameters: {
			type: "object",
			properties: { prompt: { type: "string", minLength: 1, maxLength: 16000 } },
			required: ["prompt"],
			additionalProperties: false,
		},
	},
];
