/**
 * End-to-end smoke test against a running Hub Server + Mock Connector (Iris v2.0).
 */

const HUB_URL = process.env.HUB_URL ?? "http://localhost:8765/mcp";
const API_KEY = process.env.API_KEY ?? "dev-secret-key";

async function rpc(method: string, params: Record<string, unknown> = {}) {
  const res = await fetch(HUB_URL, {
    method: "POST",
    headers: {
      "Content-Type": "application/json",
      Accept: "application/json, text/event-stream",
      Authorization: `Bearer ${API_KEY}`
    },
    body: JSON.stringify({
      jsonrpc: "2.0",
      id: Date.now(),
      method,
      params
    })
  });
  if (!res.ok) {
    throw new Error(`HTTP ${res.status}: ${await res.text()}`);
  }
  const ct = res.headers.get("content-type") ?? "";
  if (ct.includes("text/event-stream")) {
    const raw = await res.text();
    const dataLine = raw
      .split(/\r?\n/)
      .find((line) => line.startsWith("data:"));
    if (!dataLine) throw new Error(`Invalid SSE response: ${raw}`);
    return JSON.parse(dataLine.slice(5).trim());
  }
  return res.json();
}

async function main() {
  console.log("1. Listing Hub MCP tools (Door + cRevit Native surface)...");
  const listRes = await rpc("tools/list");
  const names = listRes.result.tools.map((t: any) => t.name);
  console.log("   Exposed tools:", names);
  for (const reqTool of [
    "revit_list_instances",
    "revit_health",
    "revit_find",
    "revit_get",
    "revit_tools",
    "revit_call",
    "revit_read_result",
    "revit_csharp_run",
    "revit_csharp_file",
    "revit_batch",
    "revit_export_pdf",
    "revit_undo",
    "revit_cancel",
    "revit_recipe_find",
    "revit_recipe_run",
    "revit_launch",
    "revit_stop"
  ]) {
    if (!names.includes(reqTool)) throw new Error(`Missing expected tool: ${reqTool}`);
  }

  console.log("2. Calling revit_health...");
  const healthRes = await rpc("tools/call", { name: "revit_health", arguments: {} });
  const healthData = JSON.parse(healthRes.result.content[0].text);
  if (healthData.instances.length === 0) throw new Error("No connector online.");
  const inst = healthData.instances[0];
  const docKey = inst.openDocuments[0].documentKey;
  console.log("   Online instance:", inst.instanceId);

  console.log("3. Testing unmanaged mutation guard on revit_csharp_run...");
  const guardRes = await rpc("tools/call", {
    name: "revit_csharp_run",
    arguments: { code: "return 42;", transaction_mode: "auto" }
  });
  const guardData = JSON.parse(guardRes.result.content[0].text);
  if (guardData.statusCode !== "UNMANAGED_MUTATION_REFUSED") {
    throw new Error(`Expected UNMANAGED_MUTATION_REFUSED, got ${guardData.statusCode}`);
  }

  console.log("4. Testing revit_csharp_run (read_only)...");
  const csRes = await rpc("tools/call", {
    name: "revit_csharp_run",
    arguments: { code: "return Elements<Level>().Count();", transaction_mode: "read_only" }
  });
  const csData = JSON.parse(csRes.result.content[0].text);
  if (csData.status !== "succeeded") throw new Error(`csharp_run failed: ${JSON.stringify(csData)}`);

  console.log("5. Testing revit_recipe_find & revit_recipe_run...");
  const findRes = await rpc("tools/call", { name: "revit_recipe_find", arguments: { query: "atgt" } });
  const findData = JSON.parse(findRes.result.content[0].text);
  if (findData.recipes.length === 0) throw new Error("No ATGT recipe found.");

  const runRecRes = await rpc("tools/call", {
    name: "revit_recipe_run",
    arguments: { id: "atgt-sign-audit", spec: { units: "m", filter: "BIENBAO" } }
  });
  const runRecData = JSON.parse(runRecRes.result.content[0].text);
  if (runRecData.status !== "succeeded") throw new Error(`recipe_run failed: ${JSON.stringify(runRecData)}`);

  console.log("6. Testing revit_batch & revit_export_pdf & revit_call...");
  const batchRes = await rpc("tools/call", {
    name: "revit_batch",
    arguments: {
      steps: [
        { ref: "s1", op: "tool_call", payload: { tool: "level_list", payload: {} } },
        { ref: "s2", op: "csharp_run", payload: { code: "return 1;", transactionMode: "read_only" } }
      ]
    }
  });
  const batchData = JSON.parse(batchRes.result.content[0].text);
  if (batchData.status !== "succeeded") throw new Error(`revit_batch failed: ${JSON.stringify(batchData)}`);

  const mutRes = await rpc("tools/call", {
    name: "revit_call",
    arguments: {
      tool: "parameter_batch_set_safe",
      arguments: {
        instanceId: inst.instanceId,
        documentKey: docKey,
        idempotencyKey: "e2e-idem-001",
        payload: { updates: [{ elementId: 1001, parameterName: "Comments", value: "OK" }] }
      }
    }
  });
  const mutData = JSON.parse(mutRes.result.content[0].text);
  if (mutData.status !== "succeeded") throw new Error(`parameter_batch_set_safe failed: ${JSON.stringify(mutData)}`);

  console.log("Iris v2.0 E2E smoke test PASSED.");
}

main().catch((err) => {
  console.error("E2E test FAILED:", err);
  process.exit(1);
});
