import https from "node:https";
import { createHash, randomUUID, X509Certificate } from "node:crypto";
import { readFile, open, rename, appendFile } from "node:fs/promises";
import path from "node:path";

// IDs are stable across journal retries and never derived from task text.
export function NewId()
{
	return randomUUID().replaceAll("-", "");
}

// Both chain trust and an exact leaf pin are required; requests never disable TLS verification.
export async function TlsRequest(url, client_certificate, client_key, server_certificate, body)
{
	const expected_pin = createHash("sha256").update(new X509Certificate(server_certificate).raw).digest("hex");
	return new Promise((resolve, reject) =>
	{
		const request = https.request(url, {
			method: body === undefined ? "GET" : "POST",
			cert: client_certificate,
			key: client_key,
			ca: server_certificate,
			agent: false,
			checkServerIdentity: (_host, certificate) =>
			{
				if (createHash("sha256").update(certificate.raw).digest("hex") !== expected_pin)
					return new Error("Bridge certificate pin mismatch.");
			},
			headers: { "content-type": "application/json" },
		}, response =>
		{
			let text = "";
			response.setEncoding("utf8");
			response.on("data", chunk =>
			{
				text += chunk;
				if (text.length > 1024 * 1024)
					response.destroy(new Error("Bridge response exceeds spike limit."));
			});
			response.on("error", reject);
			response.on("end", () =>
			{
				if (response.statusCode < 200 || response.statusCode >= 300)
				{
					reject(new Error(`Bridge HTTP ${response.statusCode}: ${text.slice(0, 512)}`));
					return;
				}
				try
				{
					resolve(JSON.parse(text));
				}
				catch (error)
				{
					reject(new Error(`Invalid JSON from ${new URL(url).pathname}: ${error.message}`, { cause: error }));
				}
			});
		});
		request.setTimeout(6000, () => request.destroy(new Error("Bridge request timed out.")));
		request.on("error", reject);
		request.end(body === undefined ? undefined : JSON.stringify(body));
	});
}

// Uses the identity created in the bridge's Windows-user-only state directory.
export class BridgeClient
{
	constructor(directory, config, certificate, key)
	{
		this.m_directory = directory;
		this.m_config = config;
		this.m_certificate = certificate;
		this.m_key = key;
	}

	static async Load(directory)
	{
		const [config, certificate, key] = await Promise.all([
			readFile(path.join(directory, "config.json"), "utf8").then(JSON.parse),
			readFile(path.join(directory, "identity.pem"), "utf8"),
			readFile(path.join(directory, "identity.key"), "utf8"),
		]);
		return new BridgeClient(directory, config, certificate, key);
	}

	async Request(route, body)
	{
		return TlsRequest(`https://127.0.0.1:${this.m_config.port}${route}`, this.m_certificate, this.m_key, this.m_certificate, body);
	}

	// The extension journal retains ephemeral request evidence and fixed-target messages during a bridge outage.
	async Save(name, value)
	{
		const destination = path.join(this.m_directory, name);
		const file = await open(destination + ".tmp", "w");
		try
		{
			await file.writeFile(JSON.stringify(value));
			await file.sync();
		}
		finally
		{
			await file.close();
		}
		await rename(destination + ".tmp", destination);
	}

	async Evidence(type, fields = {})
	{
		await appendFile(path.join(this.m_directory, "evidence.jsonl"), JSON.stringify({ timestamp: new Date().toISOString(), type, ...fields }) + "\n");
	}
}
