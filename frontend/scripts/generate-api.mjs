import { execFileSync, spawn } from "node:child_process";
import fs from "node:fs";
import module from "node:module";
import net from "node:net";
import os from "node:os";
import path from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";

const scriptDir = path.dirname(fileURLToPath(import.meta.url));
const frontendDir = path.resolve(scriptDir, "..");
const repoRoot = path.resolve(frontendDir, "..");
const hostProject = path.join(repoRoot, "src", "Convy", "Convy.csproj");
const outputFile = path.join(frontendDir, "src", "api.generated.ts");

// TypeScript 7 (native compiler) does not expose the JS AST factory (`ts.factory`) that
// openapi-typescript v7 uses to print `.ts` files, so redirect its `typescript` import to the
// aliased TypeScript 5 package while keeping TS 7 for `tsc` and Vite.
module.registerHooks({
  resolve(specifier, context, nextResolve) {
    if (specifier === "typescript") {
      return nextResolve("typescript-v5", context);
    }
    return nextResolve(specifier, context);
  },
});

function getFreePort() {
  return new Promise((resolve, reject) => {
    const server = net.createServer();
    server.unref();
    server.on("error", reject);
    server.listen(0, "127.0.0.1", () => {
      const address = server.address();
      if (!address || typeof address === "string") {
        server.close(() => reject(new Error("Could not allocate an ephemeral port.")));
        return;
      }
      const { port } = address;
      server.close((err) => (err ? reject(err) : resolve(port)));
    });
  });
}

function sleep(ms) {
  return new Promise((resolve) => setTimeout(resolve, ms));
}

async function fetchSchema(url, child, timeoutMs = 120_000) {
  const deadline = Date.now() + timeoutMs;
  let lastError = "host did not respond";

  while (Date.now() < deadline) {
    if (child && child.exitCode !== null) {
      throw new Error(`Convy host exited early with code ${child.exitCode}.`);
    }

    try {
      const response = await fetch(url, { headers: { Accept: "application/json" } });
      if (response.ok) {
        return await response.text();
      }
      lastError = `HTTP ${response.status} ${response.statusText}`;
    } catch (err) {
      lastError = err instanceof Error ? err.message : String(err);
    }

    await sleep(500);
  }

  throw new Error(`Timed out waiting for ${url} (${lastError}).`);
}

async function stopChild(child) {
  if (!child || child.exitCode !== null) {
    return;
  }

  const exited = new Promise((resolve) => child.once("exit", resolve));

  if (process.platform === "win32") {
    try {
      execFileSync("taskkill", ["/pid", String(child.pid), "/t", "/f"], { stdio: "ignore" });
    } catch {
      try {
        child.kill("SIGKILL");
      } catch {
        // Already gone.
      }
    }
  } else {
    try {
      process.kill(-child.pid, "SIGTERM");
    } catch {
      try {
        child.kill("SIGTERM");
      } catch {
        // Already gone.
      }
    }
  }

  await Promise.race([exited, sleep(5000)]);

  if (child.exitCode === null && process.platform !== "win32") {
    try {
      process.kill(-child.pid, "SIGKILL");
    } catch {
      try {
        child.kill("SIGKILL");
      } catch {
        // Already gone.
      }
    }
    await Promise.race([exited, sleep(2000)]);
  }
}

async function removeDirWithRetry(dir) {
  for (let attempt = 0; attempt < 5; attempt++) {
    try {
      fs.rmSync(dir, { recursive: true, force: true });
      return;
    } catch {
      await sleep(200);
    }
  }
}

/**
 * Normalizes .NET 10 Microsoft.AspNetCore.OpenApi JSON Schema quirks before TS codegen:
 * - System.Text.Json web defaults enable AllowReadingFromString, which emits
 *   `type: ["integer"|"number", "string"]` + numeric regex `pattern` on every numeric field,
 *   even though JSON responses always serialize numbers as JSON numbers.
 * - `IReadOnlyDictionary<string, object?>` emits `additionalProperties: {}`, which
 *   openapi-typescript turns into `Record<string, never>` instead of `Record<string, unknown>`.
 */
function normalizeOpenApiSchema(node) {
  if (Array.isArray(node)) {
    for (const item of node) normalizeOpenApiSchema(item);
    return;
  }
  if (!node || typeof node !== "object") {
    return;
  }

  if (
    Array.isArray(node.type) &&
    node.type.includes("string") &&
    (node.type.includes("integer") || node.type.includes("number")) &&
    typeof node.pattern === "string" &&
    node.pattern.startsWith("^-?(?:0|[1-9]")
  ) {
    const filtered = node.type.filter((t) => t !== "string");
    node.type = filtered.length === 1 ? filtered[0] : filtered;
    delete node.pattern;
  }

  if (
    node.additionalProperties &&
    typeof node.additionalProperties === "object" &&
    !Array.isArray(node.additionalProperties) &&
    Object.keys(node.additionalProperties).length === 0
  ) {
    node.additionalProperties = true;
  }

  for (const value of Object.values(node)) {
    normalizeOpenApiSchema(value);
  }
}

async function main() {
  const { default: openapiTS, astToString, COMMENT_HEADER } = await import("openapi-typescript");

  const tempDir = fs.mkdtempSync(path.join(os.tmpdir(), "convy-openapi-"));
  let child = null;
  let hostLogs = "";

  try {
    let schemaUrl = process.env.OPENAPI_URL?.trim();

    if (!schemaUrl) {
      const port = await getFreePort();
      const baseUrl = `http://127.0.0.1:${port}`;
      schemaUrl = `${baseUrl}/openapi/ui.json`;
      const dbPath = path.join(tempDir, "convy.db");

      console.log(`Starting Convy host at ${baseUrl} to export /openapi/ui.json...`);
      child = spawn(
        "dotnet",
        ["run", "--no-launch-profile", "--project", hostProject],
        {
          cwd: repoRoot,
          detached: process.platform !== "win32",
          stdio: ["ignore", "pipe", "pipe"],
          env: {
            ...process.env,
            ASPNETCORE_ENVIRONMENT: "Development",
            ASPNETCORE_URLS: baseUrl,
            Ui__Auth: "none",
            ConnectionStrings__SQLite: `Data Source=${dbPath}`,
            QBitTorrent__Url: "http://127.0.0.1:8080",
            QBitTorrent__Username: "openapi",
          },
        },
      );

      child.stdout.on("data", (chunk) => {
        hostLogs += chunk.toString();
      });
      child.stderr.on("data", (chunk) => {
        hostLogs += chunk.toString();
      });
    } else {
      console.log(`Fetching OpenAPI schema from ${schemaUrl}...`);
    }

    let schemaJson;
    try {
      schemaJson = await fetchSchema(schemaUrl, child);
    } catch (err) {
      if (hostLogs.trim()) {
        console.error("--- Convy host output ---\n" + hostLogs.trim());
      }
      throw err;
    } finally {
      await stopChild(child);
      child = null;
    }

    const parsed = JSON.parse(schemaJson);
    const pathCount = Object.keys(parsed.paths ?? {}).length;
    if (pathCount === 0) {
      throw new Error(
        "Fetched /openapi/ui.json contains no paths. Ensure the host runs with ASPNETCORE_ENVIRONMENT=Development and Ui__Auth=none.",
      );
    }

    normalizeOpenApiSchema(parsed);

    const schemaFile = path.join(tempDir, "ui.json");
    fs.writeFileSync(schemaFile, JSON.stringify(parsed, null, 2), "utf8");

    console.log(`Generating ${path.relative(repoRoot, outputFile)} from ${pathCount} OpenAPI paths...`);
    const ast = await openapiTS(pathToFileURL(schemaFile));
    const generated = `${COMMENT_HEADER ?? "/**\n * This file was auto-generated by openapi-typescript.\n * Do not make direct changes to the file.\n */\n\n"}${astToString(ast)}`;
    fs.writeFileSync(outputFile, generated, "utf8");

    console.log("Done.");
  } finally {
    await stopChild(child);
    await removeDirWithRetry(tempDir);
  }
}

main().catch((err) => {
  console.error(err instanceof Error ? err.message : err);
  process.exit(1);
});
