import assert from "node:assert/strict";
import { test } from "node:test";
import { ChooseMachine } from "../peer-status.mjs";

const desktop = { device_id: "48c8d6bff40047fb9f5c7826a54f8e1e", name: "DESKTOP-ONE" };
const laptop = { device_id: "9a1b2c3d4e5f60718293a4b5c6d7e8f9", name: "LAPTOP-TWO" };

test("a single connected machine is chosen without being named", () =>
{
	assert.deepEqual(ChooseMachine({ machines: [desktop], bindings: [] }, undefined), { machine: desktop });
});

test("with several connected machines, one must be named, ignoring case", () =>
{
	const status = { machines: [desktop, laptop], bindings: [] };
	assert.match(ChooseMachine(status, undefined).reason, /Several machines.*DESKTOP-ONE, LAPTOP-TWO/);
	assert.deepEqual(ChooseMachine(status, "laptop-two"), { machine: laptop });
	assert.match(ChooseMachine(status, "OTHER").reason, /not a connected machine/);
});

test("no machine is chosen when none is connected", () =>
{
	assert.match(ChooseMachine({ machines: [], bindings: [] }, "DESKTOP-ONE").reason, /not connected to any paired machine/);
});
