import { randomUUID } from "node:crypto";
import { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";
import { z } from "zod";
import {
  buildAdvertisedInputSchema,
  CATALOG_GROUPS,
  CATALOG_TOOLS,
  type McpCallResultEnvelope,
  type RevitInstanceInfo
} from "@revit-mcp/protocol";
import type { KnowledgeBase } from "./knowledge.js";
import type { RecipeRegistry } from "./recipes.js";
import type { ConnectorRelay } from "./relay.js";
import type { HubStore } from "./store.js";

function asJsonText(obj: unknown) {
  return {
    content: [{ type: "text" as const, text: JSON.stringify(obj) }]
  };
}

function nextCallId(): string {
  return `call_${randomUUID().replace(/-/g, "").slice(0, 16)}`;
}

export function createTenantMcpServer(deps: {
  tenantId: string;
  store: HubStore;
  relay: ConnectorRelay;
  knowledge: KnowledgeBase;
  recipes: RecipeRegistry;
}): McpServer {
  const { tenantId, store, relay, knowledge, recipes } = deps;

  const server = new McpServer({
    name: "iris-revit-mcp",
    version: "0.2.0"
  });

  function resolveTargetInstance(instanceId?: string): { instance?: RevitInstanceInfo; error?: string } {
    if (instanceId) {
      const inst = store.getInstanceForTenant(tenantId, instanceId);
      if (!inst || !inst.channelBound) {
        return { error: `INSTANCE_OFFLINE: Instance '${instanceId}' is not connected.` };
      }
      return { instance: inst };
    }
    const online = store.listInstancesForTenant(tenantId, false);
    if (online.length === 0) {
      return { error: "INSTANCE_OFFLINE: No connected Revit instance. Open Revit with Iris Connector." };
    }
    if (online.length > 1) {
      return {
        error: `MULTIPLE_INSTANCES: ${online.length} Revit instances are online (${online.map((i) => i.instanceId).join(", ")}). Pass instanceId explicitly.`
      };
    }
    return { instance: online[0] };
  }

  function resolveDocumentKey(inst: RevitInstanceInfo, documentOrKey?: string): string | undefined {
    if (documentOrKey) {
      const byKey = inst.openDocuments.find((d) => d.documentKey.toLowerCase() === documentOrKey.toLowerCase());
      if (byKey) return byKey.documentKey;
      const byTitle = inst.openDocuments.find((d) => d.title.toLowerCase() === documentOrKey.toLowerCase());
      if (byTitle) return byTitle.documentKey;
      if (/^[0-9a-f]{64}$/i.test(documentOrKey)) return documentOrKey;
    }
    const active = inst.openDocuments.find((d) => d.isActive);
    if (active) return active.documentKey;
    return inst.openDocuments[0]?.documentKey;
  }

  async function dispatchAndStore(params: {
    instanceId: string;
    tool: string;
    documentScope: "session" | "document";
    documentKey?: string;
    isMutation: boolean;
    dryRun?: boolean;
    allowUnmanaged?: boolean;
    expectedContext?: string;
    timeoutMs?: number;
    idempotencyKey?: string;
    responseDetail?: "compact_delta" | "full";
    payload: Record<string, unknown>;
  }) {
    const callId = nextCallId();
    const argsHash = store.hashArgs({
      tool: params.tool,
      instanceId: params.instanceId,
      documentKey: params.documentKey,
      dryRun: params.dryRun,
      payload: params.payload
    });

    if (params.idempotencyKey) {
      const prev = store.lookupIdempotency(tenantId, params.idempotencyKey);
      if (prev) {
        if (prev.argsHash !== argsHash) {
          return {
            schema: "mcp-call-result/1",
            status: "refused",
            statusCode: "IDEMPOTENCY_CONFLICT",
            callId,
            instanceId: params.instanceId,
            documentScope: params.documentScope,
            documentKey: params.documentKey
          };
        }
        return params.responseDetail === "compact_delta" ? prev.compactEnvelope : prev.fullEnvelope;
      }
    }

    const { full, compact } = await relay.dispatchCall({
      callId,
      tenantId,
      instanceId: params.instanceId,
      tool: params.tool,
      documentScope: params.documentScope,
      documentKey: params.documentKey,
      isMutation: params.isMutation,
      dryRun: params.dryRun,
      allowUnmanaged: params.allowUnmanaged,
      expectedContext: params.expectedContext,
      timeoutMs: params.timeoutMs,
      payload: params.payload
    });

    store.saveCall({
      callId,
      tenantId,
      tool: params.tool,
      argsHash,
      idempotencyKey: params.idempotencyKey,
      fullEnvelope: full,
      compactEnvelope: compact,
      createdAtMs: Date.now()
    });

    const chosen = !params.isMutation || params.responseDetail === "full" ? full : compact;
    const canonical = JSON.stringify(chosen);
    const slice = store.sliceText(callId, canonical, 1);
    return slice ?? chosen;
  }

  // =========================================================================
  // HUB DOOR TOOLS (Backwards-compatible with Iris v0.1 / 765T Flow pattern)
  // =========================================================================

  // 1. revit_list_instances
  server.tool(
    "revit_list_instances",
    "List connected Revit instances and their open documents (opaque 64-hex documentKey) for this account.",
    {
      include_disconnected: z.boolean().optional().default(false)
    },
    async ({ include_disconnected }) => {
      const instances = store.listInstancesForTenant(tenantId, include_disconnected).map((inst) => ({
        ...inst,
        liveCatalogVersion: relay.liveCatalogVersion,
        catalogSkew: inst.catalogVersion !== relay.liveCatalogVersion
      }));

      return asJsonText({
        schema: "hosted-instances/1",
        liveCatalogVersion: relay.liveCatalogVersion,
        instances,
        nextStep:
          instances.length === 0
            ? {
                code: "open_revit_with_connector",
                instruction: "Open Revit on your PC and ensure the Iris Revit Connector add-in is connected."
              }
            : undefined
      });
    }
  );

  // 2. revit_health (Native-style health check across one or all instances)
  server.tool(
    "revit_health",
    "Check live health (revitYear, queueDepth, openDocuments) of a targeted or all connected Revit instances.",
    {
      instanceId: z.string().optional()
    },
    async ({ instanceId }) => {
      const targets = instanceId
        ? [store.getInstanceForTenant(tenantId, instanceId)].filter((x): x is RevitInstanceInfo => Boolean(x && x.channelBound))
        : store.listInstancesForTenant(tenantId, false);

      if (targets.length === 0) {
        return asJsonText({ status: "offline", instances: [] });
      }

      const results = await Promise.all(
        targets.map(async (inst) => {
          const callId = nextCallId();
          const { full } = await relay.dispatchCall({
            callId,
            tenantId,
            instanceId: inst.instanceId,
            tool: "session_get_health",
            documentScope: "session",
            isMutation: false,
            timeoutMs: 10_000,
            payload: {}
          });
          return {
            instanceId: inst.instanceId,
            revitYear: inst.revitYear,
            machineAlias: inst.machineAlias,
            openDocuments: inst.openDocuments,
            health: full.status === "succeeded" ? full.result : { ok: false, error: full.error ?? full.statusCode }
          };
        })
      );

      return asJsonText({ status: "ok", instances: results });
    }
  );

  // 3. revit_find
  server.tool(
    "revit_find",
    "Find the right Revit catalog tools and how-to/standard cards in English or Vietnamese.",
    {
      query: z.string().min(1).max(300),
      regionProfile: z.enum(["tcvn_qcvn", "iso_iec", "en_eurocode", "us"]).optional(),
      limit: z.number().int().min(1).max(10).optional().default(5)
    },
    async ({ query, regionProfile, limit }) => {
      const terms = query
        .toLowerCase()
        .split(/\s+/)
        .filter((t) => t.length >= 2);

      const matchedTools = CATALOG_TOOLS.map((tool) => {
        const hay = `${tool.name} ${tool.group} ${tool.description} ${(tool.keywords ?? []).join(" ")}`.toLowerCase();
        const score = terms.reduce((acc, term) => acc + (hay.includes(term) ? 1 : 0), 0);
        return { tool, score };
      })
        .filter((x) => x.score > 0)
        .sort((a, b) => b.score - a.score)
        .slice(0, limit)
        .map(({ tool }) => ({
          name: tool.name,
          group: tool.group,
          description: tool.description,
          permissionLevel: tool.permissionLevel,
          documentScope: tool.documentScope,
          supportsDryRun: tool.supportsDryRun
        }));

      const cards = knowledge.search(query, regionProfile, limit).map((c) => ({
        ref: c.ref,
        kind: c.kind,
        title: c.title,
        summary: c.summary,
        relatedTools: c.relatedTools
      }));

      return asJsonText({ query, tools: matchedTools, cards });
    }
  );

  // 4. revit_get
  server.tool(
    "revit_get",
    "Read a full how-to card or engineering standard reference by ref returned from revit_find.",
    {
      ref: z.string().min(1).max(120)
    },
    async ({ ref }) => {
      const doc = knowledge.get(ref);
      if (!doc) return asJsonText({ error: "REF_NOT_FOUND", ref });
      return asJsonText(doc);
    }
  );

  // 5. revit_tools
  server.tool(
    "revit_tools",
    "Catalog door: call with {} for groups, {group} for members, or {tool}/{tools} for exact advertised input schemas.",
    {
      group: z.string().optional(),
      tool: z.string().optional(),
      tools: z.array(z.string().min(1)).max(10).optional()
    },
    async ({ group, tool, tools }) => {
      if (tool || tools) {
        const names = tool ? [tool] : (tools ?? []);
        const found = names.map((name) => {
          const def = CATALOG_TOOLS.find((t) => t.name === name);
          if (!def) return { name, error: "TOOL_NOT_FOUND" };
          return {
            name: def.name,
            group: def.group,
            description: def.description,
            permissionLevel: def.permissionLevel,
            documentScope: def.documentScope,
            supportsDryRun: def.supportsDryRun,
            inputSchema: buildAdvertisedInputSchema(def)
          };
        });
        return asJsonText({ tools: found });
      }

      if (group) {
        const grp = CATALOG_GROUPS.find((g) => g.id === group);
        if (!grp) return asJsonText({ error: "GROUP_NOT_FOUND", group });
        const members = CATALOG_TOOLS.filter((t) => t.group === group).map((t) => ({
          name: t.name,
          description: t.description,
          permissionLevel: t.permissionLevel,
          documentScope: t.documentScope,
          supportsDryRun: t.supportsDryRun
        }));
        return asJsonText({ group: grp.id, title: grp.title, tools: members });
      }

      const groups = CATALOG_GROUPS.map((g) => ({
        ...g,
        memberCount: CATALOG_TOOLS.filter((t) => t.group === g.id).length
      }));
      return asJsonText({ catalogVersion: relay.liveCatalogVersion, groups });
    }
  );

  // 6. revit_call
  server.tool(
    "revit_call",
    "Execute one catalog tool on a connected Revit instance by exact name. Read its schema via revit_tools first.",
    {
      tool: z.string().min(1),
      arguments: z.record(z.unknown())
    },
    async ({ tool, arguments: args }) => {
      const def = CATALOG_TOOLS.find((t) => t.name === tool);
      const callId = nextCallId();

      if (!def) {
        const refused: McpCallResultEnvelope = {
          schema: "mcp-call-result/1",
          status: "refused",
          statusCode: "TOOL_NOT_FOUND",
          callId,
          instanceId: String(args.instanceId ?? ""),
          documentScope: "session",
          error: {
            code: "TOOL_NOT_FOUND",
            message: `Unknown catalog tool '${tool}'. Call revit_tools to inspect available tools.`,
            errorClass: "capability"
          }
        };
        return asJsonText(refused);
      }

      const rawInstanceId = typeof args.instanceId === "string" ? args.instanceId : undefined;
      const resolved = resolveTargetInstance(rawInstanceId);
      if (!resolved.instance) {
        return asJsonText({
          schema: "mcp-call-result/1",
          status: "refused",
          statusCode: "INSTANCE_OFFLINE",
          callId,
          instanceId: rawInstanceId ?? "",
          documentScope: def.documentScope,
          error: { code: "INSTANCE_OFFLINE", message: resolved.error ?? "No online instance", errorClass: "transient" }
        });
      }

      const rawDoc = typeof args.documentKey === "string" ? args.documentKey : undefined;
      const documentKey = def.documentScope === "document" ? resolveDocumentKey(resolved.instance, rawDoc) : undefined;
      if (def.documentScope === "document" && !documentKey) {
        return asJsonText({
          schema: "mcp-call-result/1",
          status: "refused",
          statusCode: "DOCUMENT_KEY_REQUIRED",
          callId,
          instanceId: resolved.instance.instanceId,
          documentScope: def.documentScope
        });
      }

      const out = await dispatchAndStore({
        instanceId: resolved.instance.instanceId,
        tool,
        documentScope: def.documentScope,
        documentKey,
        isMutation: def.permissionLevel !== "read",
        dryRun: typeof args.dryRun === "boolean" ? args.dryRun : false,
        allowUnmanaged: typeof args.allowUnmanaged === "boolean" ? args.allowUnmanaged : true,
        expectedContext: typeof args.expectedContext === "string" ? args.expectedContext : undefined,
        idempotencyKey: typeof args.idempotencyKey === "string" ? args.idempotencyKey : undefined,
        responseDetail: args.response_detail === "full" ? "full" : "compact_delta",
        payload: (args.payload && typeof args.payload === "object" ? args.payload : {}) as Record<string, unknown>
      });
      return asJsonText(out);
    }
  );

  // 7. revit_read_result
  server.tool(
    "revit_read_result",
    "Follow an in_progress call, read a parted answer slice, or fetch full unprojected result without re-executing.",
    {
      callId: z.string().min(1),
      part: z.number().int().min(1).optional(),
      textSha256: z.string().regex(/^[0-9a-f]{64}$/).optional(),
      response_detail: z.enum(["compact_delta", "full"]).optional().default("full")
    },
    async ({ callId, part, textSha256, response_detail }) => {
      const rec = store.getCall(tenantId, callId);
      if (!rec) {
        return asJsonText({ status: "failed", statusCode: "CALL_RESULT_EXPIRED", callId });
      }
      const env = response_detail === "compact_delta" ? rec.compactEnvelope : rec.fullEnvelope;
      const canonical = JSON.stringify(env);

      if (part !== undefined) {
        const slice = store.sliceText(callId, canonical, part);
        if (!slice) return asJsonText(env);
        if (textSha256 && slice.textSha256 !== textSha256) {
          return asJsonText({ error: "answer_changed", callId });
        }
        return asJsonText(slice);
      }

      const slice = store.sliceText(callId, canonical, 1);
      return asJsonText(slice ?? env);
    }
  );

  // =========================================================================
  // CREVIT-STYLE NATIVE TOOLS (Full Revit API, Recipes, Batch, PDF, Undo, Cancel)
  // =========================================================================

  // 8. revit_csharp_run
  server.tool(
    "revit_csharp_run",
    "Compile and execute inline C# directly inside Revit (full Revit API). Globals: Doc, UiApp, UiDoc, Elements<T>(), Arg<T>(name), Spec, Print(msg), Transact(name, action). One undo checkpoint; dry_run rolls back; unmanaged Revit refuses mutations unless allow_unmanaged=true.",
    {
      code: z.string().min(1),
      instance: z.string().optional(),
      document: z.string().optional(),
      args: z.record(z.unknown()).optional(),
      spec: z.record(z.unknown()).optional(),
      transaction_mode: z.enum(["auto", "manual", "read_only", "none"]).optional().default("auto"),
      transaction_name: z.string().optional(),
      dry_run: z.boolean().optional().default(false),
      allow_unmanaged: z.boolean().optional().default(false),
      allow_no_document: z.boolean().optional().default(false),
      dialog_policy: z.enum(["dismiss", "strict", "off"]).optional().default("dismiss"),
      failure_policy: z.enum(["rollback", "resolve", "off"]).optional().default("resolve"),
      timeout_ms: z.number().int().min(1000).max(300_000).optional()
    },
    async (input) => {
      const resolved = resolveTargetInstance(input.instance);
      if (!resolved.instance) {
        return asJsonText({ status: "refused", statusCode: "INSTANCE_OFFLINE", message: resolved.error });
      }

      const isMutation = input.transaction_mode !== "read_only" && !input.dry_run;
      if (isMutation && !input.allow_unmanaged) {
        return asJsonText({
          status: "refused",
          statusCode: "UNMANAGED_MUTATION_REFUSED",
          message: "User-opened Revit sessions refuse mutating C# runs unless allow_unmanaged=true (or use transaction_mode='read_only' / dry_run=true)."
        });
      }

      const documentKey = input.allow_no_document ? undefined : resolveDocumentKey(resolved.instance, input.document);
      if (!input.allow_no_document && !documentKey) {
        return asJsonText({
          status: "refused",
          statusCode: "DOCUMENT_KEY_REQUIRED",
          message: "No open Revit document found. Open a document or set allow_no_document=true."
        });
      }

      const out = await dispatchAndStore({
        instanceId: resolved.instance.instanceId,
        tool: "csharp_run",
        documentScope: input.allow_no_document ? "session" : "document",
        documentKey,
        isMutation,
        dryRun: input.dry_run,
        allowUnmanaged: input.allow_unmanaged,
        timeoutMs: input.timeout_ms,
        responseDetail: "full",
        payload: {
          code: input.code,
          args: input.args ?? {},
          spec: input.spec,
          transactionMode: input.transaction_mode,
          transactionName: input.transaction_name,
          dialogPolicy: input.dialog_policy,
          failurePolicy: input.failure_policy,
          allowNoDocument: input.allow_no_document
        }
      });
      return asJsonText(out);
    }
  );

  // 9. revit_batch
  server.tool(
    "revit_batch",
    "Run ordered steps (tool_call | csharp_run | export_pdf) on one Revit instance, stopping at first failure unless continue_on_error=true.",
    {
      instance: z.string().optional(),
      document: z.string().optional(),
      allow_unmanaged: z.boolean().optional().default(false),
      continue_on_error: z.boolean().optional().default(false),
      steps: z
        .array(
          z.object({
            ref: z.string().optional(),
            op: z.enum(["tool_call", "csharp_run", "export_pdf"]),
            payload: z.record(z.unknown())
          })
        )
        .min(1)
        .max(30)
    },
    async (input) => {
      const resolved = resolveTargetInstance(input.instance);
      if (!resolved.instance) {
        return asJsonText({ status: "refused", statusCode: "INSTANCE_OFFLINE", message: resolved.error });
      }
      const documentKey = resolveDocumentKey(resolved.instance, input.document);

      const stepResults: Array<Record<string, unknown>> = [];
      let allSucceeded = true;

      for (let i = 0; i < input.steps.length; i++) {
        const step = input.steps[i];
        const stepRef = step.ref ?? `step_${i + 1}`;
        let toolName = step.op === "csharp_run" ? "csharp_run" : step.op === "export_pdf" ? "export_pdf" : String(step.payload.tool ?? "");
        const stepPayload =
          step.op === "tool_call"
            ? ((step.payload.arguments ?? step.payload.payload ?? {}) as Record<string, unknown>)
            : step.payload;

        if (!toolName) {
          allSucceeded = false;
          stepResults.push({ index: i, ref: stepRef, status: "failed", statusCode: "INVALID_STEP" });
          if (!input.continue_on_error) break;
          continue;
        }

        const isReadOnlyCSharp = toolName === "csharp_run" && stepPayload.transactionMode === "read_only";
        const isDryRun = Boolean(stepPayload.dryRun ?? stepPayload.dry_run);
        const isMutation = !isReadOnlyCSharp && !isDryRun && toolName !== "session_get_health" && toolName !== "level_list" && toolName !== "grid_list" && toolName !== "element_inspect";

        if (isMutation && !input.allow_unmanaged) {
          allSucceeded = false;
          stepResults.push({ index: i, ref: stepRef, tool: toolName, status: "refused", statusCode: "UNMANAGED_MUTATION_REFUSED" });
          if (!input.continue_on_error) break;
          continue;
        }

        const res = (await dispatchAndStore({
          instanceId: resolved.instance.instanceId,
          tool: toolName,
          documentScope: toolName === "session_get_health" || toolName === "document_list_open" ? "session" : "document",
          documentKey,
          isMutation,
          dryRun: isDryRun,
          allowUnmanaged: input.allow_unmanaged,
          responseDetail: "full",
          payload: stepPayload
        })) as Record<string, unknown>;

        const ok = res.status === "succeeded";
        if (!ok) allSucceeded = false;
        stepResults.push({ index: i, ref: stepRef, tool: toolName, status: res.status, statusCode: res.statusCode, result: res.result, error: res.error });
        if (!ok && !input.continue_on_error) break;
      }

      return asJsonText({
        status: allSucceeded ? "succeeded" : "failed",
        instanceId: resolved.instance.instanceId,
        documentKey,
        completedSteps: stepResults.length,
        totalSteps: input.steps.length,
        steps: stepResults
      });
    }
  );

  // 10. revit_export_pdf
  server.tool(
    "revit_export_pdf",
    "Vector PDF export of Revit sheets (Revit native PDFExportOptions API) to an absolute folder on the Revit PC.",
    {
      output_folder: z.string().min(1),
      instance: z.string().optional(),
      document: z.string().optional(),
      all_sheets: z.boolean().optional().default(false),
      sheet_numbers: z.array(z.string()).optional(),
      sheet_ids: z.array(z.number().int()).optional(),
      combine: z.boolean().optional().default(false),
      file_name: z.string().optional(),
      color: z.enum(["color", "gray", "black_line"]).optional().default("color"),
      raster: z.boolean().optional().default(false),
      timeout_ms: z.number().int().min(1000).max(300_000).optional()
    },
    async (input) => {
      const resolved = resolveTargetInstance(input.instance);
      if (!resolved.instance) {
        return asJsonText({ status: "refused", statusCode: "INSTANCE_OFFLINE", message: resolved.error });
      }
      const documentKey = resolveDocumentKey(resolved.instance, input.document);
      if (!documentKey) {
        return asJsonText({ status: "refused", statusCode: "DOCUMENT_KEY_REQUIRED" });
      }

      const out = await dispatchAndStore({
        instanceId: resolved.instance.instanceId,
        tool: "export_pdf",
        documentScope: "document",
        documentKey,
        isMutation: false,
        timeoutMs: input.timeout_ms ?? 180_000,
        responseDetail: "full",
        payload: {
          outputFolder: input.output_folder,
          allSheets: input.all_sheets,
          sheetNumbers: input.sheet_numbers ?? [],
          sheetIds: input.sheet_ids ?? [],
          combine: input.combine,
          fileName: input.file_name ?? "",
          color: input.color,
          raster: input.raster
        }
      });
      return asJsonText(out);
    }
  );

  // 11. revit_undo
  server.tool(
    "revit_undo",
    "Post one Revit Undo command on the connected Revit instance (requires allow_unmanaged=true).",
    {
      instance: z.string().optional(),
      allow_unmanaged: z.boolean().optional().default(false)
    },
    async (input) => {
      if (!input.allow_unmanaged) {
        return asJsonText({
          status: "refused",
          statusCode: "UNMANAGED_MUTATION_REFUSED",
          message: "Pass allow_unmanaged=true to post Undo on a user-opened Revit session."
        });
      }
      const resolved = resolveTargetInstance(input.instance);
      if (!resolved.instance) {
        return asJsonText({ status: "refused", statusCode: "INSTANCE_OFFLINE", message: resolved.error });
      }

      const out = await dispatchAndStore({
        instanceId: resolved.instance.instanceId,
        tool: "undo",
        documentScope: "session",
        isMutation: true,
        allowUnmanaged: true,
        responseDetail: "full",
        payload: {}
      });
      return asJsonText(out);
    }
  );

  // 12. revit_cancel
  server.tool(
    "revit_cancel",
    "Cancel a queued or running request on a connected Revit instance by callId.",
    {
      request_id: z.string().min(1),
      instance: z.string().optional()
    },
    async (input) => {
      const resolved = resolveTargetInstance(input.instance);
      if (!resolved.instance) {
        return asJsonText({ status: "refused", statusCode: "INSTANCE_OFFLINE", message: resolved.error });
      }
      const sent = relay.sendCancel(resolved.instance.instanceId, input.request_id);
      return asJsonText({
        status: sent ? "sent" : "failed",
        instanceId: resolved.instance.instanceId,
        request_id: input.request_id
      });
    }
  );

  // 13. revit_recipe_find
  server.tool(
    "revit_recipe_find",
    "Search curated Iris C# recipes (proven C# scripts with units contract and optional read-only verify.cs).",
    {
      query: z.string().optional(),
      effects: z.enum(["read_only", "edit_document", "export_only"]).optional(),
      limit: z.number().int().min(1).max(20).optional().default(10)
    },
    async ({ query, effects, limit }) => {
      const items = recipes.search(query, effects, limit);
      return asJsonText({ recipes: items });
    }
  );

  // 14. revit_recipe_run
  server.tool(
    "revit_recipe_run",
    "Run a curated Iris recipe: validates manifest (version, minRevitYear, spec.units), executes recipe.cs, then runs verify.cs (read_only) if present.",
    {
      id: z.string().min(1),
      version: z.string().optional(),
      instance: z.string().optional(),
      document: z.string().optional(),
      spec: z.record(z.unknown()).optional(),
      dry_run: z.boolean().optional().default(false),
      allow_unmanaged: z.boolean().optional().default(false),
      failure_policy: z.enum(["rollback", "resolve", "off"]).optional().default("resolve"),
      timeout_ms: z.number().int().min(1000).max(300_000).optional()
    },
    async (input) => {
      const loaded = recipes.get(input.id);
      if (!loaded) {
        return asJsonText({ status: "refused", statusCode: "RECIPE_NOT_FOUND", id: input.id });
      }
      const { manifest, recipeCode, verifyCode } = loaded;
      if (input.version && input.version !== manifest.version) {
        return asJsonText({
          status: "refused",
          statusCode: "RECIPE_VERSION_MISMATCH",
          expected: input.version,
          actual: manifest.version
        });
      }
      if (input.spec?.units && input.spec.units !== manifest.units) {
        return asJsonText({
          status: "refused",
          statusCode: "UNITS_MISMATCH",
          expectedUnits: manifest.units,
          providedUnits: input.spec.units
        });
      }

      const resolved = resolveTargetInstance(input.instance);
      if (!resolved.instance) {
        return asJsonText({ status: "refused", statusCode: "INSTANCE_OFFLINE", message: resolved.error });
      }
      if (manifest.minRevitYear && (resolved.instance.revitYear ?? 0) < manifest.minRevitYear) {
        return asJsonText({
          status: "refused",
          statusCode: "REVIT_YEAR_TOO_OLD",
          minRevitYear: manifest.minRevitYear,
          actualYear: resolved.instance.revitYear
        });
      }

      const isMutation = manifest.effects === "edit_document" && !input.dry_run;
      if (isMutation && !input.allow_unmanaged) {
        return asJsonText({
          status: "refused",
          statusCode: "UNMANAGED_MUTATION_REFUSED",
          message: "Pass allow_unmanaged=true to execute an edit_document recipe on a user-opened Revit session."
        });
      }

      const documentKey = resolveDocumentKey(resolved.instance, input.document);
      if (!documentKey) {
        return asJsonText({ status: "refused", statusCode: "DOCUMENT_KEY_REQUIRED" });
      }

      const runRes = (await dispatchAndStore({
        instanceId: resolved.instance.instanceId,
        tool: "csharp_run",
        documentScope: "document",
        documentKey,
        isMutation,
        dryRun: input.dry_run,
        allowUnmanaged: input.allow_unmanaged,
        timeoutMs: input.timeout_ms,
        responseDetail: "full",
        payload: {
          code: recipeCode,
          spec: input.spec ?? { units: manifest.units },
          args: {},
          transactionMode: manifest.transactionMode ?? (manifest.effects === "read_only" ? "read_only" : "auto"),
          transactionName: `Iris Recipe: ${manifest.id}`,
          dialogPolicy: "dismiss",
          failurePolicy: input.failure_policy
        }
      })) as Record<string, unknown>;

      let verifyRes: Record<string, unknown> | undefined;
      if (verifyCode && runRes.status === "succeeded") {
        verifyRes = (await dispatchAndStore({
          instanceId: resolved.instance.instanceId,
          tool: "csharp_run",
          documentScope: "document",
          documentKey,
          isMutation: false,
          dryRun: false,
          allowUnmanaged: true,
          timeoutMs: input.timeout_ms,
          responseDetail: "full",
          payload: {
            code: verifyCode,
            spec: input.spec ?? { units: manifest.units },
            args: { recipeResult: runRes.result ?? null },
            transactionMode: "read_only",
            dialogPolicy: "dismiss",
            failurePolicy: "off"
          }
        })) as Record<string, unknown>;
      }

      return asJsonText({
        recipe: { id: manifest.id, version: manifest.version, effects: manifest.effects, units: manifest.units },
        status: runRes.status === "succeeded" && (!verifyRes || verifyRes.status === "succeeded") ? "succeeded" : "failed",
        run: runRes,
        verify: verifyRes
      });
    }
  );

  // 15. revit_csharp_file
  server.tool(
    "revit_csharp_file",
    "Same as revit_csharp_run, but compiles and executes a saved .cs script file on the Revit PC (with optional spec or spec_path).",
    {
      file: z.string().min(1),
      instance: z.string().optional(),
      document: z.string().optional(),
      args: z.record(z.unknown()).optional(),
      spec: z.record(z.unknown()).optional(),
      spec_path: z.string().optional(),
      transaction_mode: z.enum(["auto", "manual", "read_only", "none"]).optional().default("auto"),
      transaction_name: z.string().optional(),
      dry_run: z.boolean().optional().default(false),
      allow_unmanaged: z.boolean().optional().default(false),
      allow_no_document: z.boolean().optional().default(false),
      dialog_policy: z.enum(["dismiss", "strict", "off"]).optional().default("dismiss"),
      failure_policy: z.enum(["rollback", "resolve", "off"]).optional().default("resolve"),
      timeout_ms: z.number().int().min(1000).max(300_000).optional()
    },
    async (input) => {
      const resolved = resolveTargetInstance(input.instance);
      if (!resolved.instance) {
        return asJsonText({ status: "refused", statusCode: "INSTANCE_OFFLINE", message: resolved.error });
      }

      const isMutation = input.transaction_mode !== "read_only" && !input.dry_run;
      if (isMutation && !input.allow_unmanaged) {
        return asJsonText({
          status: "refused",
          statusCode: "UNMANAGED_MUTATION_REFUSED",
          message: "User-opened Revit sessions refuse mutating C# runs unless allow_unmanaged=true."
        });
      }

      const documentKey = input.allow_no_document ? undefined : resolveDocumentKey(resolved.instance, input.document);
      if (!input.allow_no_document && !documentKey) {
        return asJsonText({
          status: "refused",
          statusCode: "DOCUMENT_KEY_REQUIRED",
          message: "No open Revit document found. Open a document or set allow_no_document=true."
        });
      }

      const out = await dispatchAndStore({
        instanceId: resolved.instance.instanceId,
        tool: "csharp_file",
        documentScope: input.allow_no_document ? "session" : "document",
        documentKey,
        isMutation,
        dryRun: input.dry_run,
        allowUnmanaged: input.allow_unmanaged,
        timeoutMs: input.timeout_ms,
        responseDetail: "full",
        payload: {
          file: input.file,
          args: input.args ?? {},
          spec: input.spec,
          specPath: input.spec_path,
          transactionMode: input.transaction_mode,
          transactionName: input.transaction_name,
          dialogPolicy: input.dialog_policy,
          failurePolicy: input.failure_policy,
          allowNoDocument: input.allow_no_document
        }
      });
      return asJsonText(out);
    }
  );

  // 16. revit_launch
  server.tool(
    "revit_launch",
    "Launch a managed Revit instance on the Windows PC via connected Iris Control Center agent (optional .rvt model path).",
    {
      year: z.number().int().min(2022).max(2027),
      model: z.string().optional(),
      machine: z.string().optional()
    },
    async ({ year, model, machine }) => {
      const callId = nextCallId();
      const res = await relay.dispatchAgentCommand(
        tenantId,
        { type: "launch_revit", callId, year, model },
        machine,
        30_000
      );
      return asJsonText(res);
    }
  );

  // 17. revit_stop
  server.tool(
    "revit_stop",
    "Stop a managed Revit instance started by revit_launch via Iris Control Center (never kills user-opened Revit).",
    {
      pid: z.number().int().positive(),
      force: z.boolean().optional().default(false),
      machine: z.string().optional()
    },
    async ({ pid, force, machine }) => {
      const callId = nextCallId();
      const res = await relay.dispatchAgentCommand(
        tenantId,
        { type: "stop_revit", callId, pid, force },
        machine,
        20_000
      );
      return asJsonText(res);
    }
  );

  return server;
}
