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
    private sealed record LaneEvent(DateTime Time, Skill Skill);
    private sealed record Incoming(DateTime Time, ActionID Action, int Amount, bool Heal);
    private sealed record DeathRecap(DateTime Time, string Name, Incoming[] Hits, long Damage, long Healing);
    private Dictionary<ulong,List<LaneEvent>> playerLanes;
    private List<LaneEvent> bossLane, raidLane;
    private DeathRecap[] deathRecaps;
    private bool timelineOpen, allActions;
    private float timelineZoom = 1, timelineStart;
    private readonly Dictionary<uint,bool> cooldownActions = new();

    private void BuildTimeline(Replay replay)
    {
        var members = damageRanks.ToDictionary(p => p.Id);
        playerLanes = members.Keys.ToDictionary(id => id, _ => new List<LaneEvent>());
        var incoming = members.Keys.ToDictionary(id => id, _ => new List<Incoming>());
        bossLane = new();
        raidLane = new();
        var bosses = replay.Encounters.Select(e => e.InstanceID).ToHashSet();
        foreach (var p in replay.Participants.Where(p => bosses.Contains(p.InstanceID)))
            foreach (var cast in p.Casts.Where(c => c.ID.Type == ActionType.Spell))
                bossLane.Add(new(cast.Time.Start, new Skill(cast.ID.ID,false,cast.Time.End,true)));
        foreach (var action in replay.Actions)
        {
            if (action.Source == null) continue;
            bool item = action.ID.Type == ActionType.Item;
            var marker = new LaneEvent(action.Timestamp,new Skill(action.ID.ID,item,action.Timestamp,false));
            if ((item || action.ID.Type == ActionType.Spell && action.ID.ID is not (7 or 8)) &&
                playerLanes.TryGetValue(action.Source.InstanceID,out var lane))
                lane.Add(marker);
            var victims = new HashSet<ulong>();
            foreach (var target in action.Targets)
                foreach (var effect in target.Effects.AsSpan())
                {
                    var recipient = effect.AtSource ? action.Source : target.Target;
                    if (recipient == null || !incoming.TryGetValue(recipient.InstanceID,out var events)) continue;
                    bool heal = effect.Type == ActionEffectType.Heal;
                    if (!heal && effect.Type is not (ActionEffectType.Damage or ActionEffectType.BlockedDamage or ActionEffectType.ParriedDamage)) continue;
                    if (effect.DamageHealValue <= 0) continue;
                    var confirmed = effect.AtSource ? target.ConfirmationSource : target.ConfirmationTarget;
                    events.Add(new(confirmed == default ? action.Timestamp : confirmed,action.ID,effect.DamageHealValue,heal));
                    if (!heal) victims.Add(recipient.InstanceID);
                }
            if (action.ID.Type == ActionType.Spell && action.Source.Type == ActorType.Enemy && victims.Count >= Math.Max(2,(members.Count+1)/2))
                raidLane.Add(marker);
        }
        var recaps = new List<DeathRecap>();
        foreach (var track in tracks.Where(t => members.ContainsKey(t.InstanceId)))
        {
            var ordered = incoming[track.InstanceId].OrderBy(e => e.Time).ToArray();
            DateTime aliveSince = first;
            foreach (var (time,dead) in track.Deaths)
            {
                if (!dead) { aliveSince=time; continue; }
                var window = ordered.Where(e => e.Time >= aliveSince && e.Time <= time && (time-e.Time).TotalSeconds <= 10).ToArray();
                recaps.Add(new(time,track.Name,window.Where(e => !e.Heal).TakeLast(3).ToArray(),
                    window.Where(e => !e.Heal).Sum(e => (long)e.Amount),window.Where(e => e.Heal).Sum(e => (long)e.Amount)));
            }
        }
        deathRecaps = recaps.OrderBy(d => d.Time).ToArray();
    }

    private bool IsTimelineCooldown(Skill skill)
    {
        if (skill.Item || allActions) return true;
        if (!cooldownActions.TryGetValue(skill.Id,out bool visible))
        {
            var row = data.GetExcelSheet<Lumina.Excel.Sheets.Action>().GetRowOrDefault(skill.Id);
            cooldownActions[skill.Id] = visible = row.HasValue && row.Value.Recast100ms >= 100;
        }
        return visible;
    }

    private void SeekFromAnalysis(DateTime time)
    {
        seconds=Math.Clamp((float)(time-first).TotalSeconds,0,(float)(last-first).TotalSeconds);
        dragSeek=null;
        playing=false;
        analysisOpen=false;
    }

    private void DrawTimeline()
    {
        float duration=Math.Max(1,(float)(last-first).TotalSeconds);
        ImGui.SetNextItemWidth(120);
        ImGui.SliderFloat("Zoom",ref timelineZoom,1,16,"%.1fx");
        ImGui.SameLine();
        ImGui.Checkbox("All player actions",ref allActions);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Default: items and actions with a base recast of at least 10 seconds.");
        float span=duration/timelineZoom;
        timelineStart=Math.Clamp(timelineStart,0,duration-span);
        if (timelineZoom>1)
        {
            ImGui.SetNextItemWidth(-1);
            ImGui.SliderFloat("##timelineStart",ref timelineStart,0,duration-span,"Start %.1f s");
        }
        float height=ImGui.GetTextLineHeightWithSpacing(), label=Math.Min(145,ImGui.GetContentRegionAvail().X*.26f);
        float width=Math.Max(1,ImGui.GetContentRegionAvail().X-label);
        var draw=ImGui.GetWindowDrawList();
        var origin=ImGui.GetCursorScreenPos()+new Vector2(label,0);
        ImGui.Dummy(new Vector2(1,height));
        float step=1;
        foreach (var interval in new float[]{1,5,10,15,30,60,120,300,600}) {step=interval; if (interval*width/span>=55) break;}
        for (float tick=MathF.Ceiling(timelineStart/step)*step;tick<=timelineStart+span;tick+=step)
        {
            float x=origin.X+(tick-timelineStart)/span*width;
            if (x+ImGui.CalcTextSize(Stamp(tick)).X<=origin.X+width) draw.AddText(new Vector2(x,origin.Y),0xffbbbbbb,Stamp(tick));
        }
        Lane("Boss casts",bossLane,false);
        Lane("Raid hits",raidLane,false);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Enemy actions that damaged at least half the recorded party (minimum two players).");
        foreach (var player in damageRanks) Lane(player.Name,playerLanes[player.Id],true,(uint)player.Job);
        ImGui.Spacing();
        ImGui.TextUnformatted($"Deaths ({deathRecaps.Length})");
        if (deathRecaps.Length == 0) { ImGui.TextDisabled("No party deaths recorded."); return; }
        ImGui.TextDisabled("Incoming action effects in the final 10 seconds. Click a time to replay.");
        if (!ImGui.BeginTable("Death recap",6,ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.Resizable)) return;
        try
        {
            foreach(var heading in new[]{"Time","Player","Last recorded hit","Last three hits","Damage taken","Raw healing"}) ImGui.TableSetupColumn(heading);
            ImGui.TableHeadersRow();
            for (int i=0;i<deathRecaps.Length;i++)
            {
                var death=deathRecaps[i];
                ImGui.TableNextRow(); ImGui.TableNextColumn();
                if (ImGui.Selectable($"{Stamp((float)(death.Time-first).TotalSeconds)}##death{i}")) SeekFromAnalysis(death.Time);
                AnalysisCell(death.Name);
                AnalysisCell(death.Hits.LastOrDefault()?.Action.Name() ?? "—");
                ImGui.TableNextColumn();
                ImGui.TextWrapped(string.Join(" → ",death.Hits.Select(h => h.Action.Name())));
                AnalysisCell($"{death.Damage:N0}"); AnalysisCell($"{death.Healing:N0}");
            }
        }
        finally { ImGui.EndTable(); }

        void Lane(string name,List<LaneEvent> events,bool filter,uint job=0)
        {
            var pos=ImGui.GetCursorScreenPos();
            ImGui.PushID(ImGui.GetCursorPosY().ToString());
            try
            {
                ImGui.Dummy(new Vector2(label+width,height+2));
                var left=pos+new Vector2(label,0);
                draw.AddRectFilled(left,left+new Vector2(width,height),0x40252525);
                draw.PushClipRect(pos,pos+new Vector2(label-2,height),true);
                var labelPos=pos;
                var jobIcon=job==0 ? null : textures.GetFromGameIcon(62100u+job).GetWrapOrDefault();
                if (jobIcon!=null)
                {
                    draw.AddImage(jobIcon.Handle,pos,pos+new Vector2(height));
                    labelPos.X+=height+3;
                }
                draw.AddText(labelPos,0xffeeeeee,name);
                draw.PopClipRect();
                for(float tick=MathF.Ceiling(timelineStart/step)*step;tick<timelineStart+span;tick+=step)
                {
                    float x=left.X+(tick-timelineStart)/span*width;
                    draw.AddLine(new Vector2(x,pos.Y),new Vector2(x,pos.Y+height),0x30555555);
                }
                int bins=Math.Max(1,(int)(width/height));
                var groups=events.Where(e => e.Time>=first.AddSeconds(timelineStart) && e.Time<=first.AddSeconds(timelineStart+span+.0001) && (!filter || IsTimelineCooldown(e.Skill)))
                    .GroupBy(e => Math.Clamp((int)(((e.Time-first).TotalSeconds-timelineStart)/span*bins),0,bins-1));
                foreach (var g in groups)
                {
                    var mark=g.First();
                    var info=SkillInfo(mark.Skill);
                    var min=left+new Vector2(g.Key*width/bins,0);
                    var max=min+new Vector2(Math.Min(height,width),height);
                    var icon=info.Icon==0 ? null : textures.GetFromGameIcon(info.Icon).GetWrapOrDefault();
                    if(icon!=null) draw.AddImage(icon.Handle,min,max);
                    else draw.AddRectFilled(min,max,0xffaf8050);
                    if(g.Skip(1).Any()) draw.AddRect(min,max,0xff79c6ff);
                    if(ImGui.IsWindowHovered() && ImGui.IsMouseHoveringRect(min,max))
                    {
                        ImGui.SetTooltip(string.Join("\n",g.Select(e => $"{Stamp((float)(e.Time-first).TotalSeconds)}  {SkillInfo(e.Skill).Name}")));
                        if(ImGui.IsMouseClicked(ImGuiMouseButton.Left)) SeekFromAnalysis(mark.Time);
                    }
                }
            }
            finally { ImGui.PopID(); }
        }
    }
}
