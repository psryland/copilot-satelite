import { createHash } from "node:crypto";

// Bind a displayed request to the exact native data, not a model-authored summary.
export function RequestHash(type, data)
{
	return createHash("sha256").update(JSON.stringify({ type, data })).digest("hex");
}

// Builds the form shown to the remote human. Only ordinary questions, one-shot approvals, and plan decisions
// can be mirrored; anything else is refused here rather than being shown in a form that cannot answer it.
export function MirrorForm(type, data)
{
	switch (type)
	{
		case "user_input.requested":
		{
			const answer = { type: "string", title: "Answer" };
			if (data.choices?.length && !data.allowFreeform)
				answer.enum = data.choices;

			return {
				message: data.question + (data.choices?.length ? `\nChoices: ${data.choices.join(", ")}` : ""),
				requestedSchema: { type: "object", properties: { answer }, required: ["answer"] },
			};
		}
		case "permission.requested":
		{
			return {
				message: `Tool permission (one request only):\n${JSON.stringify(data.permissionRequest, null, 2)}`,
				requestedSchema: { type: "object", properties: {
					decision: { type: "string", enum: ["approve-once", "reject"], title: "Decision" },
				}, required: ["decision"] },
			};
		}
		case "exit_plan_mode.requested":
		{
			if (!Array.isArray(data.actions) || !data.actions.length)
				throw new Error("Native plan request has no supported actions.");

			return {
				message: `${data.summary}\n\n${data.planContent}`,
				requestedSchema: { type: "object", properties: {
					decision: { type: "string", enum: ["approve", "reject"] },
					action: { type: "string", enum: data.actions },
					feedback: { type: "string" },
				}, required: ["decision", "action"] },
			};
		}
		case "elicitation.requested":
		{
			if (data.mode === "url" || !data.requestedSchema)
				throw new Error("Browser authentication is not an ordinary mirrored form.");

			return { message: data.message, requestedSchema: data.requestedSchema };
		}
		default:
		{
			throw new Error(`Unsupported request type: ${type}`);
		}
	}
}

// Construct only the documented pending-request response, leaving policy and mode configuration alone.
export function DecisionArguments(type, data, ui_result)
{
	if (ui_result.action !== "accept")
		throw new Error("A dismissed mirror is not a worker decision.");

	const content = ui_result.content ?? {};
	switch (type)
	{
		case "user_input.requested":
		{
			if (typeof content.answer !== "string" ||
				(data.choices?.length && !data.allowFreeform && !data.choices.includes(content.answer)))
				throw new Error("Answer does not match the native question.");

			return { requestId: data.requestId, response: { answer: content.answer, wasFreeform: !data.choices?.includes(content.answer) } };
		}
		case "permission.requested":
		{
			if (!["approve-once", "reject"].includes(content.decision))
				throw new Error("Unsupported permission scope.");

			return { requestId: data.requestId, result: content.decision === "approve-once"
				? { kind: "approve-once", approvedInteractively: true } : { kind: "reject" } };
		}
		case "exit_plan_mode.requested":
		{
			if (!["approve", "reject"].includes(content.decision) || !data.actions.includes(content.action) ||
				(content.feedback !== undefined && typeof content.feedback !== "string"))
				throw new Error("Plan response does not match offered actions.");

			return { requestId: data.requestId, response: {
				approved: content.decision === "approve", selectedAction: content.action, feedback: content.feedback,
			} };
		}
		case "elicitation.requested":
		{
			return { requestId: data.requestId, result: ui_result };
		}
		default:
		{
			throw new Error(`Unsupported request type: ${type}`);
		}
	}
}

// The worker runtime arbitrates against its own native UI; a false result must not be retried as an approval.
export async function ResolveRequest(session, type, args)
{
	switch (type)
	{
		case "user_input.requested":
		{
			return session.rpc.ui.handlePendingUserInput(args);
		}
		case "permission.requested":
		{
			return session.rpc.permissions.handlePendingPermissionRequest(args);
		}
		case "exit_plan_mode.requested":
		{
			return session.rpc.ui.handlePendingExitPlanMode(args);
		}
		case "elicitation.requested":
		{
			return session.rpc.ui.handlePendingElicitation(args);
		}
		default:
		{
			throw new Error(`Unsupported request type: ${type}`);
		}
	}
}
