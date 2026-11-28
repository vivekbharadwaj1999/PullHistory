#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Dalamud.Bindings.ImGui;

namespace PullHistory;
public sealed partial class Plugin
{
    public sealed record ReportMetrics(decimal? DamageParse, decimal? HealingParse, long? Absorbed, decimal? RaidDps = null, bool RoundedRate = false, bool EstimatedDamageParse = false, bool EstimatedHealingParse = false);
    private string importMessage;

    private ReportMetrics ReportRow(ulong player)
    {
        return playbackSettings.Reports.TryGetValue(playbackFile.Name, out var report) ? report.GetValueOrDefault(player) : null;
    }

    private void DrawReportImport()
    {
        ImGui.SameLine();
        if (ImGui.SmallButton("Report values...")) ImGui.OpenPopup("Import report values");
        if (!ImGui.BeginPopup("Import report values")) return;
        try
        {
            DrawReportLink();
            ImGui.TextUnformatted("Copy tab-separated rows with a header from this same pull.");
            ImGui.TextUnformatted("Required: Name. Optional: Parse %, Damage parse, Healing parse, Absorbed, rDPS.");
            ImGui.TextUnformatted($"Parse % imports as {(showHealing ? "healing" : "damage")} percentile. Absorbed is a damage amount.");
            if (ImGui.Button("Import clipboard for this pull"))
            {
                try
                {
                    var previous = playbackSettings.Reports.GetValueOrDefault(playbackFile.Name);
                    var report = ParseReport(ImGui.GetClipboardText(), damageRanks.ToLookup(p => p.Name,p => p.Id,StringComparer.OrdinalIgnoreCase), previous, showHealing);
                    playbackSettings.Reports[playbackFile.Name] = report;
                    pluginInterface.SavePluginConfig(playbackSettings);
                    importMessage = "Imported report values for this pull.";
                }
                catch (Exception ex) { importMessage = ex.Message; }
            }
            if (!string.IsNullOrEmpty(importMessage)) ImGui.TextUnformatted(importMessage);
        }
        finally { ImGui.EndPopup(); }
    }

    private static Dictionary<ulong,ReportMetrics> ParseReport(string input, ILookup<string,ulong> roster,
        Dictionary<ulong,ReportMetrics> previous, bool healing)
    {
        if (string.IsNullOrWhiteSpace(input) || input.Length > 65536) throw new FormatException("Copy a table with its headers first.");
        var lines = input.TrimEnd('\r','\n').Split('\n',StringSplitOptions.RemoveEmptyEntries);
        var header = lines[0].TrimEnd('\r').Split('\t').Select(s => s.Trim().ToLowerInvariant()).ToArray();
        int name = Array.FindIndex(header,s => s is "name" or "player");
        int generic = Array.IndexOf(header,"parse %");
        int damage = Array.IndexOf(header,"damage parse"), heal = Array.IndexOf(header,"healing parse");
        if (healing && heal < 0) heal = generic;
        if (!healing && damage < 0) damage = generic;
        int shield = Array.IndexOf(header,"absorbed");
        int raidDpsColumn = Array.IndexOf(header,"rdps");
        if (name < 0 || (shield < 0 && damage < 0 && heal < 0 && raidDpsColumn < 0)) throw new FormatException("Missing Name or metric header.");
        var result = previous == null ? new Dictionary<ulong,ReportMetrics>() : new(previous);
        var touched = new HashSet<ulong>();
        foreach (var line in lines.Skip(1))
        {
            var cells = line.TrimEnd('\r').Split('\t');
            if (name < cells.Length && cells[name].Trim() is "Total" or "Limit Break") continue;
            int amount = Array.IndexOf(header,"amount");
            if (cells.Length == header.Length+1 && amount>=0 && amount+1<cells.Length)
                cells = cells.Where((_,i)=>i!=amount+1).ToArray();
            if (cells.Length != header.Length) throw new FormatException("Column count differs from the header.");
            var ids = roster[cells[name].Trim()].ToArray();
            if (ids.Length != 1 || !touched.Add(ids[0])) throw new FormatException("Each row must match one unique player in this pull.");
            var prior = result.GetValueOrDefault(ids[0]);
            string Cell(int index) => index < 0 ? "" : cells[index].Trim();
            decimal? Percent(int index, decimal? old)
            {
                var s = Cell(index);
                if (s is "" or "—" or "-") return old;
                if (!decimal.TryParse(s.TrimStart('~').TrimEnd('%'),NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var value) || value < 0 || value > 100)
                    throw new FormatException("Percentiles must be between 0 and 100.");
                return value;
            }
            long? absorbed = prior?.Absorbed;
            var raw = Cell(shield);
            if (raw is not ("" or "—" or "-"))
            {
                if (!long.TryParse(raw,NumberStyles.AllowThousands,CultureInfo.InvariantCulture,out long value) || value < 0)
                    throw new FormatException("Absorbed must be a whole damage amount.");
                absorbed = value;
            }
            decimal? raidDps = prior?.RaidDps;
            bool rounded = prior?.RoundedRate ?? false;
            var raidCell = Cell(raidDpsColumn);
            if (raidCell is not ("" or "—" or "-"))
            {
                rounded = raidCell.EndsWith("K",StringComparison.OrdinalIgnoreCase);
                if (rounded) raidCell=raidCell[..^1];
                if (!System.Text.RegularExpressions.Regex.IsMatch(raidCell, @"^(?:[0-9]+|[0-9]{1,3}(?:,[0-9]{3})+)(?:\.[0-9]+)?$") ||
                    !decimal.TryParse(raidCell, NumberStyles.AllowThousands | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value))
                    throw new FormatException("Use an rDPS amount such as 42,245.6.");
                raidDps = rounded ? value*1000 : value;
            }
            result[ids[0]] = new(Percent(damage,prior?.DamageParse),Percent(heal,prior?.HealingParse),absorbed,raidDps,rounded,
                Estimated(damage,prior?.EstimatedDamageParse ?? false),Estimated(heal,prior?.EstimatedHealingParse ?? false));
            bool Estimated(int index,bool old) => Cell(index) is "" or "—" or "-" ? old : Cell(index).StartsWith('~');
        }
        if (touched.Count == 0) throw new FormatException("Include at least one player row.");
        return result;
    }
}
