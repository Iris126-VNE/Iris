using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;

namespace RevitMcpConnector.Core;

public sealed class RevitCallCommand
{
    public string CallId { get; }
    public string Tool { get; }
    public string? DocumentKey { get; }
    public bool DryRun { get; }
    public bool AllowUnmanaged { get; }
    public string PayloadJson { get; }

    public RevitCallCommand(string callId, string tool, string? documentKey, bool dryRun, bool allowUnmanaged, string payloadJson)
    {
        CallId = callId;
        Tool = tool;
        DocumentKey = documentKey;
        DryRun = dryRun;
        AllowUnmanaged = allowUnmanaged;
        PayloadJson = payloadJson;
    }
}

public sealed class ExternalEventDispatcher : IExternalEventHandler, IDisposable
{
    private readonly UIControlledApplication _uiControlledApp;
    private readonly int _revitYear;
    private readonly ExternalEvent _externalEvent;
    private readonly ConcurrentQueue<(Func<UIApplication, object> Work, TaskCompletionSource<object> Tcs)> _queue = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeCalls = new();

    private string? _blockedDialogId;
    private bool _suppressDialogs;

    public string[] SupportedTools { get; } = new[]
    {
        "session_get_health",
        "document_list_open",
        "level_list",
        "grid_list",
        "element_inspect",
        "parameter_batch_set_safe",
        "family_place_point_safe",
        "csharp_run",
        "csharp_file",
        "export_pdf",
        "undo"
    };

    public ExternalEventDispatcher(UIControlledApplication uiControlledApp, int revitYear)
    {
        _uiControlledApp = uiControlledApp;
        _revitYear = revitYear;
        _externalEvent = ExternalEvent.Create(this);
        _uiControlledApp.DialogBoxShowing += OnDialogBoxShowing;
    }

    private void OnDialogBoxShowing(object? sender, DialogBoxShowingEventArgs e)
    {
        if (!_suppressDialogs) return;
        _blockedDialogId = e.DialogId;
        e.OverrideResult((int)TaskDialogResult.Cancel);
    }

    public bool CancelCall(string callId)
    {
        if (_activeCalls.TryGetValue(callId, out var cts))
        {
            try { cts.Cancel(); } catch { /* ignore */ }
            return true;
        }
        return false;
    }

    public async Task<object[]> SnapshotOpenDocumentsAsync(CancellationToken ct)
    {
        var res = await RunOnRevitThreadAsync(uiApp => ListOpenDocs(uiApp), ct);
        return (object[])res;
    }

    public async Task<object> EnqueueAndExecuteAsync(RevitCallCommand cmd, CancellationToken ct)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _activeCalls[cmd.CallId] = linkedCts;
        try
        {
            return await RunOnRevitThreadAsync(uiApp => ExecuteCommand(uiApp, cmd, linkedCts.Token), linkedCts.Token);
        }
        catch (OperationCanceledException)
        {
            return Fail(cmd.CallId, "SCRIPT_CANCELLED", "transient", "Request was cancelled before or during execution.");
        }
        finally
        {
            _activeCalls.TryRemove(cmd.CallId, out _);
        }
    }

    private Task<object> RunOnRevitThreadAsync(Func<UIApplication, object> work, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        ct.Register(() => tcs.TrySetCanceled(ct));
        _queue.Enqueue((work, tcs));
        _externalEvent.Raise();
        return tcs.Task;
    }

    public void Execute(UIApplication app)
    {
        while (_queue.TryDequeue(out var item))
        {
            if (item.Tcs.Task.IsCanceled) continue;
            try
            {
                var result = item.Work(app);
                item.Tcs.TrySetResult(result);
            }
            catch (Exception ex)
            {
                item.Tcs.TrySetResult(new
                {
                    type = "call_result",
                    callId = "unknown",
                    status = "failed",
                    statusCode = "TOOL_CRASH",
                    error = new
                    {
                        code = "TOOL_CRASH",
                        message = ex.Message,
                        errorClass = "fatal",
                        outcomeUncertain = true
                    }
                });
            }
        }
    }

    public string GetName() => "RevitMcpConnector.ExternalEventDispatcher";

    private object ExecuteCommand(UIApplication uiApp, RevitCallCommand cmd, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            return Fail(cmd.CallId, "SCRIPT_CANCELLED", "transient", "Request was cancelled.");
        }

        _blockedDialogId = null;
        _suppressDialogs = true;
        try
        {
            if (cmd.Tool == "session_get_health")
            {
                return Ok(cmd.CallId, new { ok = true, revitYear = _revitYear, queueDepth = _queue.Count, engine = "iris-crevit-v2" });
            }

            if (cmd.Tool == "document_list_open")
            {
                return Ok(cmd.CallId, new { documents = ListOpenDocs(uiApp) });
            }

            if (cmd.Tool == "undo")
            {
                if (!cmd.AllowUnmanaged)
                {
                    return Fail(cmd.CallId, "UNMANAGED_MUTATION_REFUSED", "fatal", "allowUnmanaged=true is required for undo.");
                }
                var undoId = RevitCommandId.LookupPostableCommandId(PostableCommand.Undo);
                if (undoId is null || !uiApp.CanPostCommand(undoId))
                {
                    return Fail(cmd.CallId, "UNDO_UNAVAILABLE", "fatal", "Revit Undo command cannot be posted right now.");
                }
                uiApp.PostCommand(undoId);
                return Ok(cmd.CallId, new { posted = true, note = "Undo posted asynchronously; verify with readback." });
            }

            if (cmd.Tool == "csharp_run" || cmd.Tool == "csharp_file")
            {
                using var payloadDoc = JsonDocument.Parse(cmd.PayloadJson);
                var root = payloadDoc.RootElement;
                var allowNoDoc = root.TryGetProperty("allowNoDocument", out var andProp) && andProp.GetBoolean();
                var dialogPolicy = root.TryGetProperty("dialogPolicy", out var dp) ? (dp.GetString() ?? "dismiss") : "dismiss";
                _suppressDialogs = dialogPolicy != "off";

                Document? targetDoc = null;
                if (!allowNoDoc)
                {
                    targetDoc = ResolveDocument(uiApp, cmd.DocumentKey) ?? uiApp.ActiveUIDocument?.Document;
                    if (targetDoc is null)
                    {
                        return Fail(cmd.CallId, "DOCUMENT_NOT_FOUND", "fatal", "No open Revit document matched documentKey.");
                    }
                }

                if (cmd.Tool == "csharp_file")
                {
                    var filePath = root.TryGetProperty("file", out var fp) ? (fp.GetString() ?? "") : "";
                    if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                    {
                        return Fail(cmd.CallId, "SCRIPT_FILE_NOT_FOUND", "fatal", $"C# script file not found: '{filePath}'.");
                    }
                    var fileCode = File.ReadAllText(filePath, Encoding.UTF8);

                    object? specObj = null;
                    if (root.TryGetProperty("spec", out var sp) && sp.ValueKind != JsonValueKind.Null && sp.ValueKind != JsonValueKind.Undefined)
                    {
                        specObj = sp.Clone();
                    }
                    else if (root.TryGetProperty("specPath", out var spPathProp))
                    {
                        var spPath = spPathProp.GetString() ?? "";
                        if (!string.IsNullOrWhiteSpace(spPath))
                        {
                            if (!File.Exists(spPath))
                            {
                                return Fail(cmd.CallId, "SPEC_FILE_NOT_FOUND", "fatal", $"Spec file not found: '{spPath}'.");
                            }
                            using var spDoc = JsonDocument.Parse(File.ReadAllText(spPath, Encoding.UTF8));
                            specObj = spDoc.RootElement.Clone();
                        }
                    }

                    var mergedJson = JsonSerializer.Serialize(new
                    {
                        code = fileCode,
                        args = root.TryGetProperty("args", out var argsEl) ? (object)argsEl.Clone() : new { },
                        spec = specObj,
                        transactionMode = root.TryGetProperty("transactionMode", out var tm) ? tm.GetString() : "auto",
                        transactionName = root.TryGetProperty("transactionName", out var tn) ? tn.GetString() : null,
                        dialogPolicy,
                        failurePolicy = root.TryGetProperty("failurePolicy", out var flp) ? flp.GetString() : "resolve"
                    });
                    using var mergedDoc = JsonDocument.Parse(mergedJson);
                    return CSharpRunner.Execute(uiApp, targetDoc, cmd.CallId, mergedDoc.RootElement, cmd.DryRun, () => _blockedDialogId, ct);
                }

                return CSharpRunner.Execute(uiApp, targetDoc, cmd.CallId, root, cmd.DryRun, () => _blockedDialogId, ct);
            }

            var doc = ResolveDocument(uiApp, cmd.DocumentKey) ?? uiApp.ActiveUIDocument?.Document;
            if (doc is null)
            {
                return Fail(cmd.CallId, "DOCUMENT_NOT_FOUND", "fatal", "No open Revit document matched documentKey.");
            }

            if (cmd.Tool == "level_list")
            {
                var levels = new FilteredElementCollector(doc)
                    .OfClass(typeof(Level))
                    .Cast<Level>()
                    .OrderBy(l => l.Elevation)
                    .Select(l => new
                    {
                        id = GetElementIdValue(l.Id),
                        name = l.Name,
                        elevationMeter = Math.Round(UnitUtils.ConvertFromInternalUnits(l.Elevation, UnitTypeId.Meters), 4)
                    })
                    .ToArray();
                return Ok(cmd.CallId, new { levels });
            }

            if (cmd.Tool == "grid_list")
            {
                var grids = new FilteredElementCollector(doc)
                    .OfClass(typeof(Grid))
                    .Cast<Grid>()
                    .OrderBy(g => g.Name)
                    .Select(g =>
                    {
                        var curve = g.Curve;
                        var p0 = curve?.GetEndPoint(0);
                        var p1 = curve?.GetEndPoint(1);
                        return new
                        {
                            id = GetElementIdValue(g.Id),
                            name = g.Name,
                            startMeter = p0 != null ? new[] { ToM(p0.X), ToM(p0.Y), ToM(p0.Z) } : null,
                            endMeter = p1 != null ? new[] { ToM(p1.X), ToM(p1.Y), ToM(p1.Z) } : null
                        };
                    })
                    .ToArray();
                return Ok(cmd.CallId, new { grids });
            }

            if (cmd.Tool == "element_inspect")
            {
                using var payloadDoc = JsonDocument.Parse(cmd.PayloadJson);
                var ids = payloadDoc.RootElement.GetProperty("elementIds").EnumerateArray().Select(x => x.GetInt64()).ToArray();
                var items = ids.Select(id =>
                {
                    var el = doc.GetElement(CreateElementId(id));
                    if (el is null) return (object)new { id, found = false };
                    return new
                    {
                        id,
                        found = true,
                        name = el.Name,
                        category = el.Category?.Name ?? ""
                    };
                }).ToArray();
                return Ok(cmd.CallId, new { elements = items });
            }

            if (cmd.Tool == "parameter_batch_set_safe")
            {
                return ExecuteParameterBatchSet(doc, cmd);
            }

            if (cmd.Tool == "family_place_point_safe")
            {
                return ExecuteFamilyPlacePoint(doc, cmd);
            }

            if (cmd.Tool == "export_pdf")
            {
                return ExecuteExportPdf(doc, cmd);
            }

            return Fail(cmd.CallId, "TOOL_NOT_IMPLEMENTED", "capability", $"Tool '{cmd.Tool}' is not implemented in this connector build.");
        }
        finally
        {
            _suppressDialogs = false;
        }
    }

    private object ExecuteFamilyPlacePoint(Document doc, RevitCallCommand cmd)
    {
        using var payloadDoc = JsonDocument.Parse(cmd.PayloadJson);
        var root = payloadDoc.RootElement;
        var symbolId = root.GetProperty("familySymbolId").GetInt64();
        var levelId = root.GetProperty("levelId").GetInt64();
        var xM = root.GetProperty("xMeter").GetDouble();
        var yM = root.GetProperty("yMeter").GetDouble();
        var zM = root.TryGetProperty("zMeter", out var zp) ? zp.GetDouble() : 0.0;
        var rotDeg = root.TryGetProperty("rotationDeg", out var rp) ? rp.GetDouble() : 0.0;
        var comments = root.TryGetProperty("comments", out var cp) ? cp.GetString() : null;

        var symbol = doc.GetElement(CreateElementId(symbolId)) as FamilySymbol;
        var level = doc.GetElement(CreateElementId(levelId)) as Level;
        if (symbol is null) return Fail(cmd.CallId, "SYMBOL_NOT_FOUND", "fatal", $"FamilySymbol {symbolId} not found.");
        if (level is null) return Fail(cmd.CallId, "LEVEL_NOT_FOUND", "fatal", $"Level {levelId} not found.");

        var checkpointName = $"MCP: family_place_point_safe ({cmd.CallId})";
        long createdId = 0;

        using var tg = new TransactionGroup(doc, checkpointName);
        tg.Start();
        try
        {
            using (var tx = new Transaction(doc, "MCP Place FamilyInstance"))
            {
                tx.Start();
                if (!symbol.IsActive) symbol.Activate();
                var pt = new XYZ(FromM(xM), FromM(yM), FromM(zM));
                var inst = doc.Create.NewFamilyInstance(pt, symbol, level, StructuralType.NonStructural);
                if (Math.Abs(rotDeg) > 1e-6)
                {
                    var axis = Line.CreateBound(pt, pt + XYZ.BasisZ);
                    ElementTransformUtils.RotateElement(doc, inst.Id, axis, rotDeg * Math.PI / 180.0);
                }
                if (!string.IsNullOrEmpty(comments))
                {
                    inst.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(comments);
                }
                createdId = GetElementIdValue(inst.Id);
                tx.Commit();
            }

            if (cmd.DryRun) tg.RollBack();
            else tg.Assimilate();

            return new
            {
                type = "call_result",
                callId = cmd.CallId,
                status = "succeeded",
                statusCode = "OK",
                checkpointName = cmd.DryRun ? null : checkpointName,
                result = new { createdId, dryRun = cmd.DryRun },
                changes = new
                {
                    added = new[] { createdId },
                    modified = Array.Empty<long>(),
                    deleted = Array.Empty<long>(),
                    transactionNames = new[] { "MCP Place FamilyInstance" },
                    changeKind = cmd.DryRun ? "RolledBack" : "Committed"
                },
                warningsCount = 0
            };
        }
        catch (Exception ex)
        {
            tg.RollBack();
            return Fail(cmd.CallId, "TRANSACTION_FAILED", "fatal", ex.Message);
        }
    }

    private object ExecuteExportPdf(Document doc, RevitCallCommand cmd)
    {
        using var payloadDoc = JsonDocument.Parse(cmd.PayloadJson);
        var root = payloadDoc.RootElement;
        var outputFolder = root.GetProperty("outputFolder").GetString() ?? "";
        var allSheets = root.TryGetProperty("allSheets", out var asProp) && asProp.GetBoolean();
        var combine = root.TryGetProperty("combine", out var cbProp) && cbProp.GetBoolean();
        var fileName = root.TryGetProperty("fileName", out var fnProp) ? (fnProp.GetString() ?? "") : "";
        var color = root.TryGetProperty("color", out var colProp) ? (colProp.GetString() ?? "color") : "color";
        var raster = root.TryGetProperty("raster", out var rProp) && rProp.GetBoolean();

        var sheetNumbers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("sheetNumbers", out var snProp) && snProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in snProp.EnumerateArray())
            {
                var v = s.GetString();
                if (!string.IsNullOrWhiteSpace(v)) sheetNumbers.Add(v);
            }
        }

        var sheetIds = new HashSet<long>();
        if (root.TryGetProperty("sheetIds", out var siProp) && siProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in siProp.EnumerateArray())
            {
                if (s.TryGetInt64(out var id)) sheetIds.Add(id);
            }
        }

        var allSheetElems = new FilteredElementCollector(doc)
            .OfClass(typeof(ViewSheet))
            .Cast<ViewSheet>()
            .Where(s => !s.IsPlaceholder)
            .ToList();

        var selected = allSheets
            ? allSheetElems
            : allSheetElems.Where(s => sheetNumbers.Contains(s.SheetNumber) || sheetIds.Contains(GetElementIdValue(s.Id))).ToList();

        if (selected.Count == 0)
        {
            return Fail(cmd.CallId, "NO_SHEETS_MATCHED", "fatal", "No matching sheets found to export.");
        }

        Directory.CreateDirectory(outputFolder);
        var beforeFiles = new HashSet<string>(Directory.GetFiles(outputFolder, "*.pdf"), StringComparer.OrdinalIgnoreCase);

        var opts = new PDFExportOptions
        {
            Combine = combine,
            AlwaysUseRaster = raster,
            ColorDepth = color == "gray"
                ? ColorDepthType.GrayScale
                : color == "black_line"
                    ? ColorDepthType.BlackLine
                    : ColorDepthType.Color
        };
        if (combine && !string.IsNullOrWhiteSpace(fileName))
        {
            opts.FileName = fileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
                ? fileName.Substring(0, fileName.Length - 4)
                : fileName;
        }

        var viewIds = selected.Select(s => s.Id).ToList();
        var ok = doc.Export(outputFolder, viewIds, opts);
        var exportedFiles = Directory.GetFiles(outputFolder, "*.pdf")
            .Where(f => !beforeFiles.Contains(f) || new FileInfo(f).LastWriteTimeUtc > DateTime.UtcNow.AddMinutes(-2))
            .Select(f => new { path = f, sizeBytes = new FileInfo(f).Length })
            .ToArray();

        return Ok(cmd.CallId, new
        {
            exported = ok,
            sheetCount = selected.Count,
            sheetNumbers = selected.Select(s => s.SheetNumber).ToArray(),
            outputFolder,
            files = exportedFiles
        });
    }

    private object ExecuteParameterBatchSet(Document doc, RevitCallCommand cmd)
    {
        using var payloadDoc = JsonDocument.Parse(cmd.PayloadJson);
        var onlyEmpty = payloadDoc.RootElement.TryGetProperty("onlyEmpty", out var oe) && oe.GetBoolean();
        var updates = payloadDoc.RootElement.GetProperty("updates").EnumerateArray().ToArray();

        var modified = new HashSet<long>();
        var checkpointName = $"MCP: parameter_batch_set_safe ({cmd.CallId})";

        using var tg = new TransactionGroup(doc, checkpointName);
        tg.Start();
        try
        {
            using (var tx = new Transaction(doc, "MCP Parameter Update"))
            {
                tx.Start();
                foreach (var upd in updates)
                {
                    var elId = upd.GetProperty("elementId").GetInt64();
                    var paramName = upd.GetProperty("parameterName").GetString() ?? "";
                    var valElem = upd.GetProperty("value");

                    var el = doc.GetElement(CreateElementId(elId));
                    var param = el?.LookupParameter(paramName);
                    if (param is null || param.IsReadOnly) continue;
                    if (onlyEmpty && param.HasValue && !string.IsNullOrWhiteSpace(param.AsValueString())) continue;

                    if (param.StorageType == StorageType.String)
                    {
                        param.Set(valElem.ToString());
                        modified.Add(elId);
                    }
                    else if (param.StorageType == StorageType.Integer && valElem.TryGetInt32(out var iv))
                    {
                        param.Set(iv);
                        modified.Add(elId);
                    }
                    else if (param.StorageType == StorageType.Double && valElem.TryGetDouble(out var dv))
                    {
                        param.Set(dv);
                        modified.Add(elId);
                    }
                }
                tx.Commit();
            }

            if (_blockedDialogId is not null)
            {
                tg.RollBack();
                return Fail(cmd.CallId, "DIALOG_BLOCKED", "fatal", $"Revit dialog '{_blockedDialogId}' interrupted execution.");
            }

            if (cmd.DryRun) tg.RollBack();
            else tg.Assimilate();

            return new
            {
                type = "call_result",
                callId = cmd.CallId,
                status = "succeeded",
                statusCode = "OK",
                checkpointName = cmd.DryRun ? null : checkpointName,
                result = new { updatedCount = modified.Count, dryRun = cmd.DryRun },
                changes = new
                {
                    added = Array.Empty<long>(),
                    modified = modified.ToArray(),
                    deleted = Array.Empty<long>(),
                    transactionNames = new[] { "MCP Parameter Update" },
                    changeKind = cmd.DryRun ? "RolledBack" : "Committed"
                },
                warningsCount = 0
            };
        }
        catch (Exception ex)
        {
            tg.RollBack();
            return Fail(cmd.CallId, "TRANSACTION_FAILED", "fatal", ex.Message);
        }
    }

    private static object[] ListOpenDocs(UIApplication uiApp)
    {
        var active = uiApp.ActiveUIDocument?.Document;
        var list = new List<object>();
        foreach (Document doc in uiApp.Application.Documents)
        {
            if (doc.IsLinked) continue;
            list.Add(new
            {
                documentKey = ComputeDocumentKey(doc),
                title = doc.Title,
                isActive = active is not null && ReferenceEquals(doc, active),
                isFamilyDocument = doc.IsFamilyDocument,
                isReadOnly = doc.IsReadOnly
            });
        }
        return list.ToArray();
    }

    private static Document? ResolveDocument(UIApplication uiApp, string? documentKey)
    {
        if (string.IsNullOrWhiteSpace(documentKey)) return null;
        foreach (Document doc in uiApp.Application.Documents)
        {
            if (!doc.IsLinked && string.Equals(ComputeDocumentKey(doc), documentKey, StringComparison.OrdinalIgnoreCase))
            {
                return doc;
            }
        }
        return null;
    }

    private static string ComputeDocumentKey(Document doc)
    {
        var seed = string.IsNullOrWhiteSpace(doc.PathName) ? $"unsaved:{doc.Title}:{doc.GetHashCode()}" : doc.PathName.ToLowerInvariant();
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(seed));
        var sb = new StringBuilder(hash.Length * 2);
        foreach (var b in hash)
        {
            sb.Append(b.ToString("x2"));
        }
        return sb.ToString();
    }

    private static double ToM(double internalFeet) => Math.Round(UnitUtils.ConvertFromInternalUnits(internalFeet, UnitTypeId.Meters), 4);
    private static double FromM(double meters) => UnitUtils.ConvertToInternalUnits(meters, UnitTypeId.Meters);

    private static long GetElementIdValue(ElementId id)
    {
#if NET8_0_OR_GREATER
        return id.Value;
#else
        return id.IntegerValue;
#endif
    }

    private static ElementId CreateElementId(long id)
    {
#if NET8_0_OR_GREATER
        return new ElementId(id);
#else
        return new ElementId((int)id);
#endif
    }

    private static object Ok(string callId, object result) => new
    {
        type = "call_result",
        callId,
        status = "succeeded",
        statusCode = "OK",
        result
    };

    private static object Fail(string callId, string code, string errorClass, string message) => new
    {
        type = "call_result",
        callId,
        status = "failed",
        statusCode = code,
        error = new { code, message, errorClass }
    };

    public void Dispose()
    {
        _uiControlledApp.DialogBoxShowing -= OnDialogBoxShowing;
        _externalEvent.Dispose();
    }
}
