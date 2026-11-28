using System;
using System.IO;
using System.Text.Json;
using SpireHost.Boot;

namespace SpireHost.Driver;

/// <summary>
/// Opt-in, 100% read-only per-episode JSONL telemetry writer (--dread-telemetry FILE).
/// Opens the target with O_APPEND / FileShare.ReadWrite per episode and writes a single compact UTF-8 line,
/// holding no persistent file descriptor across fork() and safe for concurrent workers.
/// </summary>
public static class DreadTelemetry
{
    private static readonly JsonSerializerOptions s_compact = new JsonSerializerOptions { WriteIndented = false };

    public static void Append(string? path, int episodeId, EpisodeResult result)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }
        try
        {
            string full = Path.GetFullPath(path);
            string? dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            bool isLoss = result.Outcome == EpisodeOutcome.Loss;
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(new
            {
                episode_id = episodeId,
                seed = result.Seed,
                characters = result.Characters,
                dread = result.Dread,
                ascension = result.Ascension,
                result = result.Outcome.ToString(),
                floor = result.TotalFloor,
                act_reached = result.ActIndex + 1,
                boss3_reached = result.Boss3Reached,
                death_floor = isLoss ? result.TotalFloor : (int?)null,
                death_room = isLoss ? result.FinalRoom : null,
                killer = isLoss ? result.Killer : null,
                domains = result.ActDomains,
                policy_decisions = result.Counters.PolicyDecisions,
            }, s_compact);
            byte[] line = new byte[json.Length + 1];
            Buffer.BlockCopy(json, 0, line, 0, json.Length);
            line[json.Length] = (byte)'\n';
            using FileStream fs = new FileStream(full, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            fs.Write(line, 0, line.Length);
        }
        catch (Exception e)
        {
            HostLog.Error("dread-telemetry write failed (" + path + "): " + e.Message);
        }
    }
}
