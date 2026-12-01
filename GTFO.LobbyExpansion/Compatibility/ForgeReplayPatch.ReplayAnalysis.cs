using HarmonyLib;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

namespace GTFO.LobbyExpansion.Compatibility;

public partial class ForgeReplayPatch
{
    private static void PatchReplayAnalysisRecovery(Harmony harmony, Type replayer)
    {
        var analyse = AccessTools.GetDeclaredMethods(replayer)
            .FirstOrDefault(method => method.Name == "Analyse"
                && method.ReturnType.IsGenericType
                && method.ReturnType.GetGenericTypeDefinition() == typeof(Task<>));
        if (analyse is null)
        {
            LogWarning($"Skipping Forge Replay analysis recovery for {replayer.FullName}: compatible Analyse method was not found.");
            return;
        }

        try
        {
            harmony.Patch(analyse,
                postfix: new HarmonyMethod(AccessTools.Method(typeof(ForgeReplayPatch), nameof(Replayer_Analyse_Postfix))),
                finalizer: new HarmonyMethod(AccessTools.Method(typeof(ForgeReplayPatch), nameof(Replayer_Analyse_Finalizer))));
        }
        catch (Exception ex)
        {
            LogWarning($"Skipping Forge Replay analysis recovery for {replayer.FullName}::{analyse.Name}(): {ex.InnerException?.Message ?? ex.Message}");
        }
    }

    private static bool TryGetReplayAnalysisInputs(MethodBase originalMethod, object[] args, out string path, out object header, out System.Threading.CancellationToken cancellationToken)
    {
        var parameters = originalMethod.GetParameters();
        path = "";
        header = null!;
        cancellationToken = default;
        var foundPath = false;

        for (var index = 0; index < parameters.Length && index < args.Length; index++)
        {
            if (parameters[index].ParameterType == typeof(string) && args[index] is string suppliedPath)
            {
                path = suppliedPath;
                foundPath = true;
            }
            else if (parameters[index].ParameterType.Name == "ReplayHeader" && args[index] is object suppliedHeader)
            {
                header = suppliedHeader;
            }
            else if (parameters[index].ParameterType == typeof(System.Threading.CancellationToken)
                && args[index] is System.Threading.CancellationToken suppliedCancellationToken)
            {
                cancellationToken = suppliedCancellationToken;
            }
        }

        return foundPath && header is not null;
    }

    private static void Replayer_Analyse_Postfix(object[] __args, MethodBase __originalMethod, ref object __result)
    {
        if (__result is null || !TryGetReplayAnalysisInputs(__originalMethod, __args, out var path, out var header, out var cancellationToken))
            return;

        try
        {
            var taskType = __result.GetType();
            if (!taskType.IsGenericType || taskType.GetGenericTypeDefinition() != typeof(Task<>))
                return;

            var recover = AccessTools.Method(typeof(ForgeReplayPatch), nameof(RecoverReplayAnalysisTask))!
                .MakeGenericMethod(taskType.GetGenericArguments()[0]);
            __result = recover.Invoke(null, [__result, path, header, __originalMethod.DeclaringType!.Assembly, cancellationToken])!;
        }
        catch (Exception ex)
        {
            LogWarning($"Unable to monitor Forge Replay analysis task for {Path.GetFileName(path)}: {ex.InnerException?.Message ?? ex.Message}");
        }
    }

    private static Exception? Replayer_Analyse_Finalizer(Exception? __exception, object[] __args, MethodBase __originalMethod, ref object __result)
    {
        if (__exception is null)
            return null;

        if (!TryGetReplayAnalysisInputs(__originalMethod, __args, out var path, out var header, out var cancellationToken))
        {
            LogWarning($"Forge Replay analysis setup failed and its signature was not recognized: {__exception}");
            return __exception;
        }

        try
        {
            if (__originalMethod is not MethodInfo methodInfo || !methodInfo.ReturnType.IsGenericType)
                throw new InvalidOperationException("Forge Replay Analyse does not return a generic task.");

            __result = CreateReplayAnalysisFallback(path, header, __originalMethod.DeclaringType!.Assembly, methodInfo.ReturnType.GetGenericArguments()[0], cancellationToken);
            LogWarning($"Forge Replay could not prepare optional game-data estimates for {Path.GetFileName(path)}; the recording will be analyzed without those estimates. Cause: {__exception.Message}");
            return null;
        }
        catch (Exception fallbackException)
        {
            LogWarning($"Forge Replay analysis setup and fallback both failed for {Path.GetFileName(path)}. Original: {__exception}; fallback: {fallbackException}");
            return __exception;
        }
    }

    private static async Task<T> RecoverReplayAnalysisTask<T>(Task<T> analysisTask, string path, object header, Assembly assembly, System.Threading.CancellationToken cancellationToken)
    {
        try
        {
            return await analysisTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogWarning($"Forge Replay analysis failed for {Path.GetFileName(path)}; retrying without optional game-data estimates. Cause: {ex}");
            try
            {
                var fallbackTask = (Task<T>)CreateReplayAnalysisFallback(path, header, assembly, typeof(T), cancellationToken);
                return await fallbackTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception fallbackException)
            {
                LogWarning($"Forge Replay analysis retry also failed for {Path.GetFileName(path)}: {fallbackException}");
                throw new AggregateException("Forge Replay analysis and its compatibility fallback both failed.", ex, fallbackException);
            }
        }
    }

    private static object CreateReplayAnalysisFallback(string path, object header, Assembly assembly, Type analysisResultType, System.Threading.CancellationToken cancellationToken)
    {
        var fallback = AccessTools.Method(typeof(ForgeReplayPatch), nameof(RunReplayAnalysisFallbackAsync))!
            .MakeGenericMethod(analysisResultType);
        return fallback.Invoke(null, [path, header, assembly, cancellationToken])
            ?? throw new InvalidOperationException("Unable to start Forge Replay's compatibility analysis.");
    }

    private static Task<T> RunReplayAnalysisFallbackAsync<T>(string path, object header, Assembly assembly, System.Threading.CancellationToken cancellationToken) =>
        Task.Run(() => (T)RunReplayAnalysisFallback(path, header, assembly, typeof(T), cancellationToken), cancellationToken);

    private static object RunReplayAnalysisFallback(string path, object header, Assembly assembly, Type analysisResultType, System.Threading.CancellationToken cancellationToken)
    {
        var timelineType = GetTypes(assembly).FirstOrDefault(type => type.Name == "Timeline");
        var chunkLogType = GetTypes(assembly).FirstOrDefault(type => type.Name == "ChunkLog");
        var analysisType = GetTypes(assembly).FirstOrDefault(type => type.Name == "Analysis");
        var run = analysisType is null ? null : AccessTools.GetDeclaredMethods(analysisType)
            .FirstOrDefault(method => method.Name == "Run" && method.IsStatic
                && method.ReturnType == analysisResultType
                && method.GetParameters() is var parameters && parameters.Length == 8
                && parameters[0].ParameterType == timelineType
                && parameters[1].ParameterType == typeof(bool)
                && parameters[2].ParameterType == typeof(int)
                && parameters[7].ParameterType == typeof(System.Threading.CancellationToken));
        var open = chunkLogType is null ? null : AccessTools.GetDeclaredMethods(chunkLogType)
            .FirstOrDefault(method => method.Name == "Open" && method.IsStatic
                && method.GetParameters() is var parameters && parameters.Length == 2
                && parameters[0].ParameterType.IsAssignableFrom(typeof(FileStream))
                && (parameters[1].ParameterType == typeof(uint) || parameters[1].ParameterType == typeof(int)));
        var timelineConstructor = timelineType is null ? null : AccessTools.GetDeclaredConstructors(timelineType, false)
            .FirstOrDefault(constructor => constructor.GetParameters() is [{ ParameterType: var parameterType }]
                && chunkLogType is not null && parameterType == chunkLogType);
        if (timelineType is null || chunkLogType is null || analysisType is null || run is null || open is null
            || timelineConstructor is null || analysisResultType != run.ReturnType)
            throw new MissingMethodException("Forge Replay's timeline/analysis API does not match the supported fallback shape.");

#pragma warning disable S3011
        // Third-party mod internals, no public API
        // Read-only access to three named ReplayHeader members; fallback aborts if any are missing.
        var properties = header.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
#pragma warning restore S3011
        var exact = properties.FirstOrDefault(property => property.Name == "RecorderIsHost")?.GetValue(header) as bool?;
        var recorderSlot = properties.FirstOrDefault(property => property.Name == "RecorderSlot")?.GetValue(header) as int?;
        var players = properties.FirstOrDefault(property => property.Name == "Players")?.GetValue(header);
        if (exact is null || recorderSlot is null || players is null)
            throw new MissingMemberException("Forge Replay ReplayHeader is missing recorder or player metadata.");

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var chunkVersion = open.GetParameters()[1].ParameterType == typeof(uint) ? 13u : 13;
        var chunkLog = open.Invoke(null, [stream, chunkVersion])
            ?? throw new InvalidOperationException("Forge Replay ChunkLog.Open returned null.");
        var timeline = timelineConstructor.Invoke([chunkLog]);
        return run.Invoke(null, [timeline, exact.Value, recorderSlot.Value, null, null, null, players, cancellationToken])
            ?? throw new InvalidOperationException("Forge Replay Analysis.Run returned null.");
    }

#pragma warning disable S3011
    // Diagnostic: Analysis.Run swallows report failures into ReportFailure; surface them.
    // The known third-party result property is read only to report a string; no unrelated members are invoked or changed.
    private static void LogReportFailure_Postfix(object __result)
    {
        var failure = __result?.GetType()
            .GetProperty("ReportFailure", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?.GetValue(__result) as string;

        if (!string.IsNullOrEmpty(failure))
            LogWarning($"Forge Replay run report failed: {failure}");
    }
#pragma warning restore S3011

}
