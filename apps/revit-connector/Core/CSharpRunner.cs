using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;

namespace RevitMcpConnector.Core;

public sealed class IrisFailuresPreprocessor : IFailuresPreprocessor
{
    private readonly string _policy;
    public List<string> Warnings { get; } = new();
    public List<string> Errors { get; } = new();

    public IrisFailuresPreprocessor(string policy)
    {
        _policy = policy;
    }

    public FailureProcessingResult PreprocessFailures(FailuresAccessor failuresAccessor)
    {
        var messages = failuresAccessor.GetFailureMessages();
        foreach (var msg in messages)
        {
            var desc = msg.GetDescriptionText();
            var severity = msg.GetSeverity();
            if (severity == FailureSeverity.Warning)
            {
                Warnings.Add(desc);
                if (_policy == "resolve")
                {
                    failuresAccessor.DeleteWarning(msg);
                }
            }
            else if (severity == FailureSeverity.Error)
            {
                Errors.Add(desc);
                if (_policy == "resolve" && msg.HasResolutions())
                {
                    failuresAccessor.ResolveFailure(msg);
                }
                else if (_policy == "rollback")
                {
                    return FailureProcessingResult.ProceedWithRollBack;
                }
            }
        }
        return _policy == "resolve" && Errors.Count > 0
            ? FailureProcessingResult.ProceedWithCommit
            : FailureProcessingResult.Continue;
    }
}

public sealed class CSharpGlobals
{
    private readonly string _failurePolicy;
    private readonly List<string> _prints = new();

    public Document? Doc { get; }
    public UIApplication UiApp { get; }
    public UIDocument? UiDoc => UiApp.ActiveUIDocument;
    public Dictionary<string, JsonElement> Args { get; }
    public JsonElement? Spec { get; }
    public CancellationToken CancelToken { get; }
    public IReadOnlyList<string> Prints => _prints;
    public List<string> Warnings { get; } = new();

    public CSharpGlobals(
        Document? doc,
        UIApplication uiApp,
        Dictionary<string, JsonElement> args,
        JsonElement? spec,
        string failurePolicy,
        CancellationToken cancelToken)
    {
        Doc = doc;
        UiApp = uiApp;
        Args = args;
        Spec = spec;
        _failurePolicy = failurePolicy;
        CancelToken = cancelToken;
    }

    public void Print(object? message)
    {
        _prints.Add(message?.ToString() ?? "null");
    }

    public T Arg<T>(string name, T defaultValue = default!)
    {
        if (string.Equals(name, "spec", StringComparison.OrdinalIgnoreCase) && Spec.HasValue)
        {
            return JsonSerializer.Deserialize<T>(Spec.Value.GetRawText()) ?? defaultValue;
        }
        if (Args.TryGetValue(name, out var elem))
        {
            return JsonSerializer.Deserialize<T>(elem.GetRawText()) ?? defaultValue;
        }
        return defaultValue;
    }

    public string SpecString(string name, string defaultValue = "")
    {
        if (Spec.HasValue && Spec.Value.ValueKind == JsonValueKind.Object && Spec.Value.TryGetProperty(name, out var prop))
        {
            return prop.ValueKind == JsonValueKind.String ? (prop.GetString() ?? defaultValue) : prop.ToString();
        }
        return defaultValue;
    }

    public double SpecDouble(string name, double defaultValue = 0)
    {
        if (Spec.HasValue && Spec.Value.ValueKind == JsonValueKind.Object && Spec.Value.TryGetProperty(name, out var prop) && prop.TryGetDouble(out var d))
        {
            return d;
        }
        return defaultValue;
    }

    public bool SpecBool(string name, bool defaultValue = false)
    {
        if (Spec.HasValue && Spec.Value.ValueKind == JsonValueKind.Object && Spec.Value.TryGetProperty(name, out var prop) && (prop.ValueKind == JsonValueKind.True || prop.ValueKind == JsonValueKind.False))
        {
            return prop.GetBoolean();
        }
        return defaultValue;
    }

    public IEnumerable<T> Elements<T>() where T : Element
    {
        if (Doc is null) return Array.Empty<T>();
        return new FilteredElementCollector(Doc).OfClass(typeof(T)).Cast<T>();
    }

    public long ElementIdValue(ElementId id)
    {
#if NET8_0_OR_GREATER
        return id.Value;
#else
        return id.IntegerValue;
#endif
    }

    public ElementId CreateElementId(long id)
    {
#if NET8_0_OR_GREATER
        return new ElementId(id);
#else
        return new ElementId((int)id);
#endif
    }

    public void Transact(string name, Action action)
    {
        if (Doc is null) throw new InvalidOperationException("Doc is null; cannot start a Transaction.");
        using var tx = new Transaction(Doc, name);
        if (_failurePolicy != "off")
        {
            var opts = tx.GetFailureHandlingOptions();
            var proc = new IrisFailuresPreprocessor(_failurePolicy);
            opts.SetFailuresPreprocessor(proc);
            tx.SetFailureHandlingOptions(opts);
            tx.Start();
            action();
            tx.Commit();
            Warnings.AddRange(proc.Warnings);
        }
        else
        {
            tx.Start();
            action();
            tx.Commit();
        }
    }
}

public static class CSharpRunner
{
    private static ScriptOptions BuildScriptOptions()
    {
        var assemblies = new[]
        {
            typeof(object).Assembly,
            typeof(Enumerable).Assembly,
            typeof(List<>).Assembly,
            typeof(JsonDocument).Assembly,
            typeof(Document).Assembly,
            typeof(UIApplication).Assembly,
            typeof(CSharpGlobals).Assembly
        };

        return ScriptOptions.Default
            .WithReferences(assemblies.Distinct())
            .WithImports(
                "System",
                "System.Collections.Generic",
                "System.Linq",
                "System.Text",
                "System.Text.Json",
                "Autodesk.Revit.DB",
                "Autodesk.Revit.UI",
                "Autodesk.Revit.DB.Structure");
    }

    public static object Execute(
        UIApplication uiApp,
        Document? doc,
        string callId,
        JsonElement payload,
        bool dryRun,
        Func<string?> getBlockedDialogId,
        CancellationToken cancelToken)
    {
        var code = payload.TryGetProperty("code", out var codeProp) ? (codeProp.GetString() ?? "") : "";
        if (string.IsNullOrWhiteSpace(code))
        {
            return new
            {
                type = "call_result",
                callId,
                status = "failed",
                statusCode = "EMPTY_CODE",
                error = new { code = "EMPTY_CODE", message = "C# code is empty.", errorClass = "fatal" }
            };
        }

        var transactionMode = payload.TryGetProperty("transactionMode", out var tm) ? (tm.GetString() ?? "auto") : "auto";
        var transactionName = payload.TryGetProperty("transactionName", out var tn) && !string.IsNullOrWhiteSpace(tn.GetString())
            ? tn.GetString()!
            : $"Iris C# ({callId})";
        var dialogPolicy = payload.TryGetProperty("dialogPolicy", out var dp) ? (dp.GetString() ?? "dismiss") : "dismiss";
        var failurePolicy = payload.TryGetProperty("failurePolicy", out var fp) ? (fp.GetString() ?? "resolve") : "resolve";

        var argsDict = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        if (payload.TryGetProperty("args", out var argsElem) && argsElem.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in argsElem.EnumerateObject())
            {
                argsDict[prop.Name] = prop.Value.Clone();
            }
        }

        JsonElement? specElem = null;
        if (payload.TryGetProperty("spec", out var sp) && sp.ValueKind != JsonValueKind.Null && sp.ValueKind != JsonValueKind.Undefined)
        {
            specElem = sp.Clone();
        }

        var globals = new CSharpGlobals(doc, uiApp, argsDict, specElem, failurePolicy, cancelToken);

        Script<object> script;
        try
        {
            script = CSharpScript.Create<object>(code, BuildScriptOptions(), typeof(CSharpGlobals));
            var diagnostics = script.Compile(cancelToken);
            var compileErrors = diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
            if (compileErrors.Length > 0)
            {
                return new
                {
                    type = "call_result",
                    callId,
                    status = "failed",
                    statusCode = "COMPILE_ERROR",
                    error = new
                    {
                        code = "COMPILE_ERROR",
                        message = string.Join(Environment.NewLine, compileErrors.Select(e => e.ToString())),
                        errorClass = "fatal"
                    }
                };
            }
        }
        catch (Exception ex)
        {
            return new
            {
                type = "call_result",
                callId,
                status = "failed",
                statusCode = "COMPILE_EXCEPTION",
                error = new { code = "COMPILE_EXCEPTION", message = ex.Message, errorClass = "fatal" }
            };
        }

        object? returnVal = null;
        var shouldUseGroup = doc is not null && transactionMode != "none";
        var effectiveDryRun = dryRun || transactionMode == "read_only";

        if (shouldUseGroup)
        {
            using var tg = new TransactionGroup(doc!, transactionName);
            tg.Start();
            try
            {
                if (transactionMode == "auto")
                {
                    globals.Transact(transactionName, () =>
                    {
                        var state = script.RunAsync(globals, cancelToken).GetAwaiter().GetResult();
                        returnVal = state.ReturnValue;
                    });
                }
                else
                {
                    var state = script.RunAsync(globals, cancelToken).GetAwaiter().GetResult();
                    returnVal = state.ReturnValue;
                }

                var blocked = getBlockedDialogId();
                if (dialogPolicy == "strict" && blocked is not null)
                {
                    tg.RollBack();
                    return new
                    {
                        type = "call_result",
                        callId,
                        status = "failed",
                        statusCode = "DIALOG_BLOCKED",
                        error = new { code = "DIALOG_BLOCKED", message = $"Strict dialog_policy failed on dialog '{blocked}'.", errorClass = "fatal" }
                    };
                }

                if (effectiveDryRun)
                {
                    tg.RollBack();
                }
                else
                {
                    tg.Assimilate();
                }
            }
            catch (OperationCanceledException)
            {
                tg.RollBack();
                return new
                {
                    type = "call_result",
                    callId,
                    status = "failed",
                    statusCode = "SCRIPT_CANCELLED",
                    error = new { code = "SCRIPT_CANCELLED", message = "C# execution was cancelled.", errorClass = "transient" }
                };
            }
            catch (Exception ex)
            {
                tg.RollBack();
                return new
                {
                    type = "call_result",
                    callId,
                    status = "failed",
                    statusCode = "SCRIPT_RUNTIME_ERROR",
                    error = new { code = "SCRIPT_RUNTIME_ERROR", message = ex.ToString(), errorClass = "fatal" }
                };
            }
        }
        else
        {
            try
            {
                var state = script.RunAsync(globals, cancelToken).GetAwaiter().GetResult();
                returnVal = state.ReturnValue;
            }
            catch (OperationCanceledException)
            {
                return new
                {
                    type = "call_result",
                    callId,
                    status = "failed",
                    statusCode = "SCRIPT_CANCELLED",
                    error = new { code = "SCRIPT_CANCELLED", message = "C# execution was cancelled.", errorClass = "transient" }
                };
            }
            catch (Exception ex)
            {
                return new
                {
                    type = "call_result",
                    callId,
                    status = "failed",
                    statusCode = "SCRIPT_RUNTIME_ERROR",
                    error = new { code = "SCRIPT_RUNTIME_ERROR", message = ex.ToString(), errorClass = "fatal" }
                };
            }
        }

        // Safely materialize returnValue to JSON element so serialization never fails on Revit proxy objects
        object? safeValue;
        try
        {
            var json = JsonSerializer.Serialize(returnVal);
            using var parsed = JsonDocument.Parse(json);
            safeValue = parsed.RootElement.Clone();
        }
        catch
        {
            safeValue = returnVal?.ToString();
        }

        return new
        {
            type = "call_result",
            callId,
            status = "succeeded",
            statusCode = "OK",
            checkpointName = effectiveDryRun || !shouldUseGroup ? null : transactionName,
            result = new
            {
                value = safeValue,
                prints = globals.Prints.ToArray(),
                warnings = globals.Warnings.ToArray(),
                dryRun = effectiveDryRun,
                transactionMode
            },
            warningsCount = globals.Warnings.Count
        };
    }
}
