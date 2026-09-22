import { strict as assert } from "node:assert";
import { test } from "node:test";
import { ReadConfig } from "../config.mjs";

// A configuration the bridge would really write, which each test then spoils one field of.
function Valid()
{
	return {
		pipe_name: "CopilotSatelite.paul",
		bootstrap_token: "abc",
		expected_session_id: "session",
		instance_id: "instance",
		peer_device_id: "device",
		role: "worker",
	};
}

test("a configuration the bridge wrote is accepted", () =>
{
	const config = Valid();
	assert.deepEqual(ReadConfig(config), config);
});

test("both roles are allowed", () =>
{
	assert.equal(ReadConfig({ ...Valid(), role: "proxy" }).role, "proxy");
	assert.equal(ReadConfig({ ...Valid(), role: "worker" }).role, "worker");
});

test("a role that is neither side of a relay is refused", () =>
{
	assert.throws(() => ReadConfig({ ...Valid(), role: "listener" }), /proxy or worker/);
});

test("a missing field is refused by name", () =>
{
	const config = Valid();
	delete config.bootstrap_token;
	assert.throws(() => ReadConfig(config), /bootstrap_token/);
});

test("an empty field is refused, because it would connect as nobody", () =>
{
	assert.throws(() => ReadConfig({ ...Valid(), expected_session_id: "" }), /expected_session_id/);
});

test("a field of the wrong type is refused", () =>
{
	assert.throws(() => ReadConfig({ ...Valid(), pipe_name: 42 }), /pipe_name/);
});

test("a field this extension does not understand is refused rather than ignored", () =>
{
	assert.throws(() => ReadConfig({ ...Valid(), reply_to: "somewhere" }), /reply_to/);
});

test("something that is not an object at all is refused", () =>
{
	assert.throws(() => ReadConfig(null), /not an object/);
	assert.throws(() => ReadConfig([]), /not an object/);
	assert.throws(() => ReadConfig("worker"), /not an object/);
});
