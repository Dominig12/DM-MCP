using System.Diagnostics;
using System.Text.Json;

internal static class ChangeValidation
{
    private static JsonElement Read(string json)
    {
        using var doc=JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    internal static async Task<string> Run(Workspace workspace,string mode,long? afterRevision,long? expectedRevision,
        bool compile,string profile,int limit,int timeoutSeconds,bool trackArtifact,string? testProfile,CancellationToken token)
    {
        if(mode is not ("parse" or "check"))throw new ArgumentException("Expected parse or check diagnostic mode.");
        if(limit is <1 or >100)throw new ArgumentOutOfRangeException(nameof(limit),"Expected 1..100.");
        if(timeoutSeconds is <1 or >1800)throw new ArgumentOutOfRangeException(nameof(timeoutSeconds),"Expected 1..1800 seconds.");
        // Validate execution permissions and profile names before starting
        // any diagnostics, compilation or configured test process.
        var selectedTest=testProfile is null?null:workspace.Tests.Select(testProfile);
        BuildPlan? plan=null;
        if(compile)
        {
            if(Environment.GetEnvironmentVariable("DM_MCP_ALLOW_BUILD")!="1")
                throw new InvalidOperationException("Compilation disabled. Set DM_MCP_ALLOW_BUILD=1 explicitly.");
            plan=ProjectBuild.Plan(workspace,profile);
        }
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        var ct=timeout.Token;
        var started=Stopwatch.GetTimestamp();
        var revision=workspace.CurrentRevision;
        if(afterRevision is <0||afterRevision>revision)throw new ArgumentException("Invalid afterRevision.");
        JsonElement? journal=null,historical=null,diagnostics=null,compilation=null,testResult=null;
        string compileStatus=compile?"not_started":"not_requested";
        bool Current()=>workspace.CurrentRevision==revision;
        string Report(string status,string? reason=null)
            =>JsonSerializer.Serialize(new {
                status,reason,revision,currentRevision=workspace.CurrentRevision,mode,
                elapsedMs=Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                journal,historicalImpact=historical,diagnostics,
                compilation=new {requested=compile,status=compileStatus,profile=plan?.profile,backend=plan?.backend,result=compilation},
                projectTests=new {requested=selectedTest is not null,profile=testProfile,status=testResult?.GetProperty("status").GetString()??(selectedTest is null?"not_requested":"not_run"),result=testResult},
                runtimeTestsRun=false,
                coverage="One observed host revision, project-wide diagnostic summary and one bounded diagnostic page. Optional journal is a filesystem event page, not a content diff. Historical impact is pre-edit include/macro evidence, not complete dependency coverage. Compilation and operator-configured tests are optional and may write files. Test results are process exit evidence, not parsed assertions or proof of runtime execution; no implicit DreamDaemon launch. Revision checks are not a transactional filesystem snapshot."
            });
        if(expectedRevision.HasValue&&expectedRevision.Value!=revision)return Report("stale","expected_revision_mismatch");
        if(afterRevision.HasValue)
        {
            journal=Read(workspace.Changes(afterRevision.Value,revision,limit));
            // Historical analysis must precede Graph(): the latter can
            // discard the retained pre-edit semantic worker.
            historical=Read(await workspace.ChangeImpact(afterRevision,revision,0,limit,ct));
            if(!Current())return Report("stale","workspace_changed_during_impact");
        }
        diagnostics=Read(await workspace.Graph("diagnostics","",mode,false,0,limit,ct,
            severity:"all",timeoutSeconds:timeoutSeconds,expectedRevision:revision));
        if(!Current())return Report("stale","workspace_changed_during_diagnostics");
        var data=diagnostics.Value;
        if(data.TryGetProperty("error",out _))return Report("incomplete","diagnostics_unavailable");
        bool fatal=data.GetProperty("fatalParse").GetBoolean();
        int errors=data.GetProperty("summary").GetProperty("error").GetInt32();
        bool checkerSkipped=mode=="check"&&!data.GetProperty("checkerRan").GetBoolean();
        if(fatal||errors>0)
        {
            if(compile)compileStatus="skipped_static_errors";
            return Report("failed","static_errors");
        }
        if(checkerSkipped)
        {
            if(compile)compileStatus="skipped_incomplete_diagnostics";
            return Report("incomplete","checker_not_run");
        }
        if(plan is not null)
        {
            // Gate-level revision check immediately before process launch.
            // Recheck the authorization just as for standalone compilation.
            if(Environment.GetEnvironmentVariable("DM_MCP_ALLOW_BUILD")!="1")
                throw new InvalidOperationException("Compilation disabled.");
            var output=Read(await workspace.Builds.Compile(plan,timeoutSeconds,revision,trackArtifact,ct));
            if(output.TryGetProperty("error",out _))
            {
                compileStatus="skipped_stale";
                return Report("stale","workspace_changed_before_compile");
            }
            int exit=output.GetProperty("exitCode").GetInt32();
            compilation=JsonSerializer.SerializeToElement(new {exitCode=exit,output=output.GetProperty("result"),diagnostics=output.GetProperty("diagnostics"),
                buildEvidence=output.GetProperty("buildEvidence")});
            compileStatus=exit==0?"passed":"failed";
            if(!Current())return Report("stale","workspace_changed_during_compile");
            if(exit!=0)return Report("failed","compilation_failed");
        }
        if(selectedTest is not null)
        {
            testResult=Read(await workspace.Tests.Run(selectedTest,revision,ct));
            var testStatus=testResult.Value.GetProperty("status").GetString();
            if(!Current()||testStatus=="stale")return Report("stale","workspace_changed_during_tests");
            if(testStatus=="failed")return Report("failed","project_tests_failed");
            if(testStatus!="passed")return Report("incomplete","project_tests_incomplete");
        }
        return Current()?Report("passed"):Report("stale","workspace_changed");
    }
}
