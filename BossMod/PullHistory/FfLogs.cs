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
    private bool linkedSession;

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
        linkedSession=true;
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
        if(linkedSession && analysisSummary.Outcome=="Success") StartReportLookup();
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
        if(pendingReport?.IsCompleted!=true) return;
        var task=pendingReport;
        pendingReport=null;
        try { StoreReport(task.GetAwaiter().GetResult(),false); importMessage="Loaded rDPS and available damage parses for the matched fight."; }
        catch(Exception ex) { importMessage=ex.Message; }
    }

    private static async Task<string> FetchRanks(string code,string id,string secret,DateTime start,double duration,CancellationToken ct)
    {
        using var auth=new HttpRequestMessage(HttpMethod.Post,"https://www.fflogs.com/oauth/token");
        auth.Headers.Authorization=new AuthenticationHeaderValue("Basic",Convert.ToBase64String(Encoding.UTF8.GetBytes(id+":"+secret)));
        auth.Content=new FormUrlEncodedContent(new Dictionary<string,string>{{"grant_type","client_credentials"}});
        using var tokenResponse=await logsHttp.SendAsync(auth,ct).ConfigureAwait(false);
        if (!tokenResponse.IsSuccessStatusCode) throw new InvalidOperationException($"FF Logs authentication failed ({(int)tokenResponse.StatusCode}). Check the API client fields.");
        using var tokenDoc=JsonDocument.Parse(await tokenResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var token=tokenDoc.RootElement.GetProperty("access_token").GetString();
        var info=await Query("query($c:String!){reportData{report(code:$c){startTime fights{id startTime endTime kill}}}}",new { c=code });
        var report=info.GetProperty("reportData").GetProperty("report");
        if(report.ValueKind!=JsonValueKind.Object) throw new InvalidOperationException("FF Logs could not read that report.");
        int fight=MatchFight(report,new DateTimeOffset(start).ToUnixTimeMilliseconds(),duration);
        var ranked=await Query("query($c:String!,$f:Int!){reportData{report(code:$c){rankings(fightIDs:[$f],playerMetric:rdps,compare:Parses,timeframe:Today)}}}",new {c=code,f=fight});
        var data=ranked.GetProperty("reportData").GetProperty("report").GetProperty("rankings");
        if(data.ValueKind!=JsonValueKind.Object || !data.TryGetProperty("data",out var entries) || entries.GetArrayLength()!=1)
            throw new InvalidOperationException("FF Logs has no published rankings for this fight.");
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
            using var response=await logsHttp.SendAsync(request,ct).ConfigureAwait(false);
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
