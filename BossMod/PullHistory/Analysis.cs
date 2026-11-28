#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using BossMod;
using Dalamud.Bindings.ImGui;

namespace PullHistory;
public sealed partial class Plugin
{
    private sealed record AbilityResult(ActionID Skill, OutputTotals Total);
    private sealed record PlayerResult(ulong Id, string Name, ulong Job, OutputTotals Total, int Deaths,
        AbilityResult[] Damage, AbilityResult[] Healing);
    private PlayerResult[] damageRanks = [], healingRanks = [];
    private PullSummary analysisSummary;
    private ulong analysisPlayer;
    private bool analysisOpen, showHealing;

    private void BuildAnalysis(Dictionary<(ulong Player,ActionID Skill),OutputTotals> output, HashSet<ulong> members)
    {
        var grouped = output.ToLookup(pair => pair.Key.Player);
        var players = tracks.Where(t => !t.Enemy && members.Contains(t.InstanceId))
            .GroupBy(t => t.InstanceId).Select(group =>
            {
                var actor = group.Last();
                var skills = grouped[group.Key].Select(p => new AbilityResult(p.Key.Skill,p.Value)).ToArray();
                var total = new OutputTotals(skills.Sum(s => s.Total.Damage),skills.Sum(s => s.Total.Healing),
                    skills.Sum(s => s.Total.Effective),skills.Sum(s => s.Total.Excess));
                return new PlayerResult(group.Key,actor.Name,actor.JobId,total,group.Sum(t => t.Deaths.Count(d => d.Item2)),
                    skills.Where(s => s.Total.Damage > 0).OrderByDescending(s => s.Total.Damage).ToArray(),
                    skills.Where(s => s.Total.Healing > 0).OrderByDescending(s => s.Total.Healing).ToArray());
            }).ToArray();
        damageRanks = players.OrderByDescending(p => p.Total.Damage).ToArray();
        healingRanks = players.OrderByDescending(p => p.Total.Healing).ToArray();
    }

    private void DrawAnalysis()
    {
        ImGui.Separator();
        ImGui.TextUnformatted($"{analysisSummary.Outcome}    Combat {analysisSummary.Duration}");
        ImGui.SameLine();
        DrawOutput(0,last,false);
        if (ImGui.RadioButton("Damage",!showHealing)) showHealing=false;
        ImGui.SameLine();
        if (ImGui.RadioButton("Healing",showHealing)) showHealing=true;

        var ranks = showHealing ? healingRanks : damageRanks;
        var selected = ranks.FirstOrDefault(p => p.Id == analysisPlayer) ?? ranks.FirstOrDefault();
        if (selected == null) { ImGui.TextDisabled("No recorded party members."); return; }
        analysisPlayer=selected.Id;
        var partyTotal = outputHistory.TryGetValue(0,out var samples) ? samples[^1].Item2 : default;
        long partyAmount = showHealing ? partyTotal.Healing : partyTotal.Damage;
        double elapsed = (last-first).TotalSeconds;
        var highestRaidDps = showHealing ? 0m : ranks.Max(player => ReportRow(player.Id)?.RaidDps ?? 0m);
        var amountLabel = showHealing ? "Healing" : "Damage";

        DrawReportImport();
        if (EligibleForAutoRanks() && !string.IsNullOrEmpty(autoStatus)) ImGui.TextDisabled(autoStatus);
        if (showHealing)
            ImGui.TextWrapped("Effective healing and overheal are estimated from HP before each heal. Raw HPS includes both. Missing HP samples remain unclassified.");
        if (ImGui.BeginTable(showHealing ? "Party healing" : "Party damage",showHealing ? 9 : 7,ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.Resizable))
        {
            try
            {
                foreach(var column in (showHealing ? new[]{"Player","Raw healing","Eff. (est.)","Overheal (est.)","Absorbed","Raw HPS","Party share","Parse %","Deaths"} : new[]{"Player",amountLabel,"Recorded DPS","rDPS","Party share","Parse %","Deaths"})) ImGui.TableSetupColumn(column);
                ImGui.TableHeadersRow();
                foreach(var row in ranks)
                {
                    long amount = showHealing ? row.Total.Healing : row.Total.Damage;
                    ImGui.TableNextRow(); ImGui.TableNextColumn();
                    var icon=row.Job == 0 ? null : textures.GetFromGameIcon(62100u+(uint)row.Job).GetWrapOrDefault();
                    if(icon!=null){ImGui.Image(icon.Handle,new Vector2(ImGui.GetTextLineHeight())); ImGui.SameLine();}
                    if(ImGui.Selectable($"{row.Name}##{row.Id}",row.Id==analysisPlayer))
                    {
                        analysisPlayer=row.Id;
                        selected=row;
                    }
                    AnalysisCell($"{amount:N0}");
                    var report = ReportRow(row.Id);
                    if (showHealing)
                    {
                        AnalysisCell($"{row.Total.Effective:N0}");
                        AnalysisCell($"{row.Total.Excess:N0}");
                        AnalysisCell(report?.Absorbed?.ToString("N0") ?? "—");
                        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Reported damage absorbed by this player's shields. Local shield snapshots combine all sources.");
                    }
                    ImGui.TableNextColumn();
                    var highest = showHealing ? ranks[0].Total.Healing : ranks[0].Total.Damage;
                    ImGui.ProgressBar(highest > 0 ? (float)amount/highest : 0, new Vector2(-1,ImGui.GetTextLineHeight()), $"{(elapsed>0 ? amount/elapsed : 0):N0}");
                    ImGui.TableNextColumn();
                    if (!showHealing)
                    {
                        if (report?.RaidDps is decimal raidDps)
                            ImGui.ProgressBar(highestRaidDps > 0 ? (float)(raidDps / highestRaidDps) : 0,
                                new Vector2(-1, ImGui.GetTextLineHeight()), report.RoundedRate ? $"~{raidDps/1000:0.0}K" : $"{raidDps:N1}");
                        else
                            ImGui.TextDisabled("—");
                        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Raid-contributing DPS from this pull's report. Import Name and rDPS under Report values.");
                        ImGui.TableNextColumn();
                    }
                    float share=partyAmount>0 ? (float)amount/partyAmount : 0;
                    ImGui.ProgressBar(share,new Vector2(-1,ImGui.GetTextLineHeight()),$"{share:P1}");
                    var percentile = showHealing ? report?.HealingParse : report?.DamageParse;
                    var estimate = showHealing ? report?.EstimatedHealingParse : report?.EstimatedDamageParse;
                    AnalysisCell(percentile.HasValue ? (estimate==true ? "~" : "")+percentile.Value.ToString("0.##") : "—");
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip("Percentile from a matching external report. A dash means unavailable.");
                    AnalysisCell(row.Deaths.ToString());
                }
            }
            finally { ImGui.EndTable(); }
        }
        ImGui.Spacing();
        ImGui.TextUnformatted($"{selected.Name} · {amountLabel} by action");
        var breakdown = showHealing ? selected.Healing : selected.Damage;
        if (breakdown.Length == 0) { ImGui.TextDisabled("No recorded output for this metric."); return; }
        if (!ImGui.BeginTable(showHealing ? "Healing breakdown" : "Damage breakdown",showHealing ? 5 : 3,ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.Resizable)) return;
        try
        {
            ImGui.TableSetupColumn("Action"); ImGui.TableSetupColumn(amountLabel); ImGui.TableSetupColumn("Player share");
            if (showHealing) { ImGui.TableSetupColumn("Effective (est.)"); ImGui.TableSetupColumn("Overheal (est.)"); }
            ImGui.TableHeadersRow();
            foreach(var skill in breakdown)
            {
                ImGui.TableNextRow(); ImGui.TableNextColumn();
                var name=skill.Skill.Name();
                ImGui.TextUnformatted(string.IsNullOrEmpty(name) ? $"{skill.Skill.Type} {skill.Skill.ID}" : name);
                long amount=showHealing ? skill.Total.Healing : skill.Total.Damage;
                long total=showHealing ? selected.Total.Healing : selected.Total.Damage;
                AnalysisCell($"{amount:N0}"); AnalysisCell($"{(double)amount/total:P1}");
                if (showHealing) { AnalysisCell($"{skill.Total.Effective:N0}"); AnalysisCell($"{skill.Total.Excess:N0}"); }
            }
        }
        finally { ImGui.EndTable(); }
    }

    private static void AnalysisCell(string value)
    {
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(value);
    }
}
