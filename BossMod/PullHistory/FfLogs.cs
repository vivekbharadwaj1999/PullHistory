#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;

namespace PullHistory;
public sealed partial class Plugin
{
    private static readonly HttpClient logsHttp = new() { Timeout=TimeSpan.FromSeconds(20) };
    private string reportUrl="", clientId="", clientSecret="";
    private Task<string> pendingReport;
    private string autoStatus;
    private int automaticAttempts;
    private DateTime retryAt;
    private bool automaticPending;

    private void DrawAutomaticReports()
    {
        ImGui.Separator();
        ImGui.TextUnformatted("FF Logs for future clears");
        if (playbackSettings.AutoRanksFromUtc != default)
        {
            ImGui.TextUnformatted("Automatic lookup enabled.");
            if (ImGui.Button("Disable automatic lookup"))
            {
                playbackSettings.AutoRanksFromUtc=default;
                pluginInterface.SavePluginConfig(playbackSettings);
                try
                {
                    ReportCredential.Remove();
                }
                catch (Exception ex) { log.Warning(ex,"Could not remove saved FF Logs credential."); }
                clientId=clientSecret="";
                if (automaticPending) { playbackCancel?.Cancel(); pendingReport=null; automaticPending=false; }
                autoStatus=null;
            }
        }
        else
        {
            ImGui.InputText("API client ID##auto",ref clientId,128);
            ImGui.InputText("API client secret##auto",ref clientSecret,256,ImGuiInputTextFlags.Password);
            ImGui.TextUnformatted("Saved in Windows Credential Manager. Uses your character's public reports.");
            if (ImGui.Button("Enable for future fights"))
            {
                try
                {
                    if(string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret)) throw new InvalidOperationException("Enter both FF Logs API client fields.");
                    ReportCredential.Save(clientId.Trim(),clientSecret.Trim());
                    playbackSettings.AutoRanksFromUtc=DateTime.UtcNow;
                    pluginInterface.SavePluginConfig(playbackSettings);
                    autoStatus="Enabled for future fights.";
                }
                catch(Exception ex) { autoStatus=ex.Message; }
            }
        }
        if (!string.IsNullOrEmpty(autoStatus)) ImGui.TextWrapped(autoStatus);
        ImGui.Separator();
    }

    private bool EligibleForAutoRanks() => playbackSettings.AutoRanksFromUtc!=default &&
        first.ToUniversalTime()>=playbackSettings.AutoRanksFromUtc && analysisSummary.Outcome=="Success";

    private void StartAutomaticReport()
    {
        try
        {
            var state=BossMod.Service.PlayerState;
            var name=state.CharacterName.ToString();
            var home=state.HomeWorld.Value;
            string server=home.Name.ExtractText().ToLowerInvariant();
            string region=home.DataCenter.Value.Region.RowId switch {1=>"JP",2=>"NA",3=>"EU",4=>"OC",_=>""};
            if(region.Length==0 || !damageRanks.Any(p=>p.Name==name)) throw new InvalidOperationException("Open this clear on a participating character to match FF Logs.");
            var pair=ReportCredential.Load();
            automaticPending=true;
            automaticAttempts++;
            retryAt=DateTime.MaxValue;
            autoStatus="Looking for this clear in FF Logs…";
            pendingReport=FetchRanks(null,pair.Id,pair.Secret,first.ToUniversalTime(),(last-first).TotalSeconds,playbackCancel.Token,name,server,region);
        }
        catch(Exception ex) { autoStatus=ex.Message; retryAt=DateTime.MaxValue; }
    }

    private void DrawReportLink()
    {
        ImGui.InputText("FF Logs report URL",ref reportUrl,512);
        ImGui.InputText("API client ID",ref clientId,128);
        ImGui.InputText("API client secret",ref clientSecret,256,ImGuiInputTextFlags.Password);
        ImGui.TextUnformatted("Use your FF Logs API client. Credentials last for this plugin session.");
        if (pendingReport==null && ImGui.Button("Match fight and load rankings")) StartReportLookup();
        if (pendingReport!=null) ImGui.TextDisabled("Checking FF Logs...");
        ImGui.Separator();
    }

    private void StartReportLookup()
    {
        var match=Regex.Match(reportUrl.Trim(),@"^https://(?:www\.)?fflogs\.com/reports/([a-zA-Z0-9]{16})(?:[/#?].*)?$");
        if (!match.Success || string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
        {
            importMessage="Enter a report URL and both FF Logs API client fields.";
            return;
        }
        automaticPending=false;
        importMessage=null;
        pendingReport=FetchRanks(match.Groups[1].Value,clientId.Trim(),clientSecret.Trim(),first.ToUniversalTime(),(last-first).TotalSeconds,playbackCancel.Token);
    }

    private void LoadReportForPull()
    {
        var seed=playbackFile.FullName+".report.tsv";
        if (!playbackSettings.Reports.ContainsKey(playbackFile.Name) && File.Exists(seed))
        {
            try
            {
                if(new FileInfo(seed).Length>65536) throw new FormatException("Report table too large.");
                StoreReport(File.ReadAllText(seed),false);
            }
            catch(Exception ex) { importMessage=ex.Message; }
        }
        retryAt=DateTime.MaxValue;
        automaticAttempts=0;
        automaticPending=false;
        autoStatus=null;
        if(EligibleForAutoRanks() && !(playbackSettings.Reports.GetValueOrDefault(playbackFile.Name)?.Values.Any(v=>v.RaidDps.HasValue && !v.RoundedRate && v.DamageParse.HasValue) ?? false))
            StartAutomaticReport();
    }

    private void StoreReport(string text,bool healing)
    {
        var previous=playbackSettings.Reports.GetValueOrDefault(playbackFile.Name);
        var metrics=ParseReport(text,damageRanks.ToLookup(p=>p.Name,p=>p.Id,StringComparer.OrdinalIgnoreCase),previous,healing);
        playbackSettings.Reports[playbackFile.Name]=metrics;
        pluginInterface.SavePluginConfig(playbackSettings);
    }

    private void FinishReportLookup()
    {
        if(pendingReport==null && DateTime.UtcNow>=retryAt && EligibleForAutoRanks()) StartAutomaticReport();
        if(pendingReport?.IsCompleted!=true) return;
        var task=pendingReport;
        pendingReport=null;
        try { StoreReport(task.GetAwaiter().GetResult(),false); importMessage="Loaded rDPS and available damage parses for the matched fight."; }
        catch(Exception ex)
        {
            importMessage=ex.Message;
            if(automaticPending && automaticAttempts<4 && ex is PendingRanksException)
            {
                retryAt=DateTime.UtcNow.AddSeconds(60*automaticAttempts);
                importMessage+=" Checking again while this pull is open.";
            }
        }
        if(automaticPending) autoStatus=importMessage;
        automaticPending=false;
    }

    private sealed class PendingRanksException(string message) : Exception(message);

    private static async Task<string> FetchRanks(string code,string id,string secret,DateTime start,double duration,CancellationToken ct,string character=null,string server=null,string region=null,HttpClient transport=null)
    {
        transport??=logsHttp;
        using var auth=new HttpRequestMessage(HttpMethod.Post,"https://www.fflogs.com/oauth/token");
        auth.Headers.Authorization=new AuthenticationHeaderValue("Basic",Convert.ToBase64String(Encoding.UTF8.GetBytes(id+":"+secret)));
        auth.Content=new FormUrlEncodedContent(new Dictionary<string,string>{{"grant_type","client_credentials"}});
        using var tokenResponse=await transport.SendAsync(auth,ct).ConfigureAwait(false);
        if (!tokenResponse.IsSuccessStatusCode) throw new InvalidOperationException($"FF Logs authentication failed ({(int)tokenResponse.StatusCode}). Check the API client fields.");
        using var tokenDoc=JsonDocument.Parse(await tokenResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var token=tokenDoc.RootElement.GetProperty("access_token").GetString();
        long utcStart=new DateTimeOffset(start).ToUnixTimeMilliseconds();
        int fight;
        if(code==null)
        {
            var recent=await Query("query($n:String!,$s:String!,$r:String!){characterData{character(name:$n,serverSlug:$s,serverRegion:$r){recentReports(limit:25){data{code startTime endTime}}}}}",new { n=character,s=server,r=region });
            var actor=recent.GetProperty("characterData").GetProperty("character");
            if(actor.ValueKind!=JsonValueKind.Object || !actor.TryGetProperty("recentReports",out var reports) || reports.ValueKind!=JsonValueKind.Object)
                throw new PendingRanksException("No visible FF Logs reports found for this character yet.");
            fight=0;
            foreach(var candidate in reports.GetProperty("data").EnumerateArray())
            {
                if(candidate.GetProperty("startTime").GetDouble()>utcStart+30000 || candidate.GetProperty("endTime").GetDouble()<utcStart-30000) continue;
                var candidateCode=candidate.GetProperty("code").GetString();
                var report=await ReadReport(candidateCode);
                if(report.ValueKind!=JsonValueKind.Object) continue;
                try { fight=MatchFight(report,utcStart,duration); }
                catch(InvalidOperationException) { continue; }
                code=candidateCode;
                break;
            }
            if(code==null) throw new PendingRanksException("Waiting for a visible FF Logs report that contains this clear.");
        }
        else
        {
            var report=await ReadReport(code);
            if(report.ValueKind!=JsonValueKind.Object) throw new InvalidOperationException("FF Logs could not read that report.");
            fight=MatchFight(report,utcStart,duration);
        }

        async Task<JsonElement> ReadReport(string reportCode)
        {
            var info=await Query("query($c:String!){reportData{report(code:$c){startTime fights{id startTime endTime kill}}}}",new {c=reportCode});
            return info.GetProperty("reportData").GetProperty("report");
        }
        var ranked=await Query("query($c:String!,$f:Int!){reportData{report(code:$c){rankings(fightIDs:[$f],playerMetric:rdps,compare:Parses,timeframe:Today)}}}",new {c=code,f=fight});
        var data=ranked.GetProperty("reportData").GetProperty("report").GetProperty("rankings");
        if(data.ValueKind!=JsonValueKind.Object || !data.TryGetProperty("data",out var entries) || entries.GetArrayLength()!=1)
            throw new PendingRanksException("FF Logs has no published rankings for this fight.");
        var players=entries[0].GetProperty("roles").EnumerateObject().SelectMany(role=>role.Value.GetProperty("characters").EnumerateArray()).Where(p=>!p.TryGetProperty("id_2",out _) && p.TryGetProperty("amount",out var v) && v.ValueKind==JsonValueKind.Number).ToArray();
        if(players.Length==0) throw new InvalidOperationException("No ranked players returned.");
        var missing=players.Where(p=>!p.TryGetProperty("name",out var n) || string.IsNullOrWhiteSpace(n.GetString())).Select(p=>p.GetProperty("id").GetInt32()).Distinct().ToArray();
        JsonElement names=default;
        if(missing.Length>0)
        {
            var aliases=string.Join(" ",missing.Select(i=>$"p{i}:character(id:{i}){{name}}"));
            names=(await Query("{characterData{"+aliases+"}}",new {})).GetProperty("characterData");
        }
        var rows=new StringBuilder("Name\trDPS\tDamage parse");
        foreach(var p in players)
        {
            var name=p.TryGetProperty("name",out var n) ? n.GetString() : null;
            if(string.IsNullOrWhiteSpace(name)) name=names.GetProperty("p"+p.GetProperty("id").GetInt32()).GetProperty("name").GetString();
            var pct=p.TryGetProperty("rankPercent",out var percent) && percent.ValueKind==JsonValueKind.Number ? percent.GetDecimal().ToString(CultureInfo.InvariantCulture) : "—";
            rows.Append('\n').Append(name).Append('\t').Append(p.GetProperty("amount").GetDecimal().ToString(CultureInfo.InvariantCulture)).Append('\t').Append(pct);
        }
        return rows.ToString();

        async Task<JsonElement> Query(string query,object variables)
        {
            using var request=new HttpRequestMessage(HttpMethod.Post,"https://www.fflogs.com/api/v2/client");
            request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);
            request.Content=JsonContent.Create(new {query,variables});
            using var response=await transport.SendAsync(request,ct).ConfigureAwait(false);
            if(!response.IsSuccessStatusCode) throw new InvalidOperationException($"FF Logs returned HTTP {(int)response.StatusCode}.");
            using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if(json.RootElement.TryGetProperty("errors",out _)) throw new InvalidOperationException("FF Logs declined the report query. Check report visibility and access.");
            return json.RootElement.GetProperty("data").Clone();
        }
    }

    private static int MatchFight(JsonElement report,long localStart,double seconds)
    {
        long origin=report.GetProperty("startTime").GetInt64();
        var matches=report.GetProperty("fights").EnumerateArray().Where(f=>{
            double from=f.GetProperty("startTime").GetDouble(), to=f.GetProperty("endTime").GetDouble();
            return f.GetProperty("kill").ValueKind==JsonValueKind.True && Math.Abs(origin+from-localStart)<=30000 && Math.Abs((to-from)/1000-seconds)<=30;
        }).ToArray();
        if(matches.Length!=1) throw new InvalidOperationException("No unique clear matches this pull's start time and duration in the report.");
        return matches[0].GetProperty("id").GetInt32();
    }
}
