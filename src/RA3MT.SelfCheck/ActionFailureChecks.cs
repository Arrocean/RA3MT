using System.Reflection;
using RA3MT.Core.Features;
using RA3MT.Core.Features.Abstractions;
using RA3MT.Core.Features.EngineAdapters;
using RA3MT.Core.Features.Host;
using RA3MT.Core.Memory;

namespace RA3MT.SelfCheck;

internal static class ActionFailureChecks
{
    private const string ReadFailure = "模拟读取失败";

    private sealed class FailedReadMemory : IInjectionMemory
    {
        public byte[] Read(nuint address, int size) => throw new InvalidOperationException(ReadFailure);
        public void Write(nuint address, ReadOnlySpan<byte> data) => throw new NotSupportedException();
        public nuint Alloc(nuint size, uint protect = 0x40) => throw new NotSupportedException();
    }

    public static void Run()
    {
        using var engine = new TrainerEngine();
        using var process = new ProcessMemory(Environment.ProcessId);
        // The production entry point requires an attached session. Supply only
        // its liveness handle and feature states, without attaching or writing.
        const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(TrainerEngine).GetField("_mem", privateInstance)!.SetValue(engine, process);
        typeof(TrainerEngine).GetProperty(nameof(TrainerEngine.Attached))!.SetValue(engine, true);
        var states = (Dictionary<string, IFeatureState>)typeof(TrainerEngine)
            .GetField("_featureStates", privateInstance)!.GetValue(engine)!;

        const string version = "1.13";
        const uint imageBase = 0x400000;
        var memory = new FailedReadMemory();
        var logs = new List<string>();
        engine.Log += logs.Add;
        var services = new FeatureServiceRegistry()
            .Register<IBridgeGateway>(new BridgeGateway(_ => true, (_, _) =>
            {
                SelectionActions.EnumerateRankTargets(memory, engine.Data, version, imageBase);
                return (true, "");
            }))
            .Register<ISpawnGateway>(new SpawnGateway(true,
                () => SpawnActions.EnumerateCopyTargets(memory, engine.Data, version, imageBase).Select(t => t.holder).ToArray(),
                () => null, () => SpawnActions.GetSelectionAnchor(memory, engine.Data, version, imageBase),
                (_, _) => throw new NotSupportedException(), (_, _, _, _, _, _) => throw new NotSupportedException(),
                (_, _) => throw new NotSupportedException()));
        var context = new FeatureContext
        {
            Session = new SessionSnapshot
            {
                Memory = memory, Version = version, ImageBase = imageBase, Pid = 0,
                ProcessPath = "", ResolvedSites = 0, TotalSites = 0,
            },
            Symbols = null!, Data = engine.Data,
            Host = new FeatureHost
            {
                Memory = memory, Services = services, Symbols = null!,
                Log = logs.Add, NotifyStateChanged = () => { },
            },
        };

        var failures = new List<string>();
        foreach (var (id, arg) in new[] { ("sel_lv", ""), ("sel_copy", ""), ("mcv_allied", "allied"), ("sel_hpmax", "") })
        {
            if (!engine.Registry.TryGet(id, out var feature)) throw new Exception("Missing action " + id);
            states[id] = feature.CreateState(context);
            logs.Clear();
            try
            {
                var (ok, message) = engine.ExecuteAction(id, arg);
                if (ok || !message.Contains(ReadFailure) || !logs.Any(line => line.Contains(id) && line.Contains(ReadFailure)))
                    failures.Add($"{id}: missing failure result or log");
                else
                    Console.WriteLine($"PASS action failure boundary: {id} reports a read failure");
            }
            catch (InvalidOperationException ex) when (ex.Message == ReadFailure)
            {
                failures.Add($"{id}: read exception escaped ExecuteAction");
            }
        }

        if (failures.Count > 0) throw new Exception(string.Join(Environment.NewLine, failures));
    }
}
