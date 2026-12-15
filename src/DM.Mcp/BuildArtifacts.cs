using System.Security.Cryptography;
using System.Text.Json;

internal sealed class BuildArtifacts(Workspace workspace)
{
    private readonly SemaphoreSlim control=new(1,1);
    private sealed record Artifact(string file,long bytes,string sha256,DateTime modifiedUtc);
    private sealed record Evidence(string id,long revision,string dme,string sourceFingerprint,Artifact artifact,DateTimeOffset completedUtc);
    private Evidence? latest;
    private static StringComparer Paths=>OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal;

    private string ArtifactPath(string dme)=>workspace.FileInRoot(Path.ChangeExtension(dme,".dmb"),".dmb",false);
    private async Task<Artifact?> ObserveArtifact(string path,CancellationToken token)
    {
        for(FileSystemInfo? item=new FileInfo(path);item is not null;item=item is FileInfo fi?fi.Directory:((DirectoryInfo)item).Parent)
        {
            // File may not exist before a clean compilation; parent links
            // are still rejected, including a linked workspace directory.
            if(item.Exists&&(item.Attributes&FileAttributes.ReparsePoint)!=0)
                throw new InvalidOperationException("Linked build artifact paths are unsupported.");
        }
        if(!File.Exists(path))return null;
        var before=new FileInfo(path);
        long bytes=before.Length;
        var modified=before.LastWriteTimeUtc;
        if(bytes>512L*1024*1024)throw new InvalidOperationException("DMB exceeds 512 MiB observation limit.");
        await using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,true);
        var hash=Convert.ToHexStringLower(await SHA256.HashDataAsync(stream,token));
        var after=new FileInfo(path);
        if(after.Length!=bytes||after.LastWriteTimeUtc!=modified)
            throw new InvalidOperationException("DMB changed during observation.");
        return new(Path.GetRelativePath(workspace.Root,path).Replace('\\','/'),bytes,hash,modified);
    }

    private static bool ObservationFailure(Exception e)=>e is IOException or UnauthorizedAccessException or InvalidOperationException;
    internal async Task<string> Compile(BuildPlan plan,int timeoutSeconds,long? expectedRevision,bool trackArtifact,CancellationToken token)
    {
        if(Environment.GetEnvironmentVariable("DM_MCP_ALLOW_BUILD")!="1")throw new InvalidOperationException("Compilation disabled.");
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds,1,1800)));
        var ct=timeout.Token;
        await control.WaitAsync(ct);
        try
        {
            var revision=expectedRevision??workspace.CurrentRevision;
            if(workspace.CurrentRevision!=revision)
                return JsonSerializer.Serialize(new {error="Workspace changed before compilation.",revision=workspace.CurrentRevision});
            latest=null; // Any attempted build supersedes the last observation.
            string status=!trackArtifact?"not_requested":plan.backend!="dreammaker"?"unsupported_backend":"pending";
            string? detail=null;
            string? dme=null,artifactPath=null,source=null;
            Artifact? beforeArtifact=null;
            if(status=="pending")
            {
                try
                {
                    dme=workspace.Dme();
                    // BuildPlan is generated before entering the service.
                    if(plan.arguments.Length!=1||!Paths.Equals(plan.arguments[0],dme))
                        throw new InvalidOperationException("Selected DME changed before build.");
                    artifactPath=ArtifactPath(dme);
                    var before=await workspace.Snapshots.ObserveBuildSources(ct);
                    if(before.revision!=revision||before.skippedLinks!=0)
                        throw new InvalidOperationException("Source revision changed or linked inputs were skipped.");
                    source=before.fingerprint;
                    beforeArtifact=await ObserveArtifact(artifactPath,ct);
                }
                catch(Exception e) when(ObservationFailure(e)){status="observation_unavailable";detail=e.Message;}
            }
            if(Environment.GetEnvironmentVariable("DM_MCP_ALLOW_BUILD")!="1")throw new InvalidOperationException("Compilation disabled.");
            using var doc=JsonDocument.Parse(await workspace.RunForRevision(plan.executable,plan.arguments,timeoutSeconds,revision,ct));
            var output=doc.RootElement;
            if(output.TryGetProperty("error",out _))return output.GetRawText();
            int exit=output.GetProperty("exitCode").GetInt32();
            if(status=="pending")
            {
                if(exit!=0)status="compile_failed";
                else if(workspace.CurrentRevision!=revision)status="source_revision_changed";
                else
                {
                    try
                    {
                        var after=await workspace.Snapshots.ObserveBuildSources(ct);
                        var artifact=await ObserveArtifact(artifactPath!,ct);
                        if(after.revision!=revision||workspace.CurrentRevision!=revision||after.fingerprint!=source||
                            after.skippedLinks!=0||!Paths.Equals(workspace.Dme(),dme))status="source_changed";
                        else if(artifact is null)status="artifact_missing";
                        else if(beforeArtifact==artifact)status="artifact_unchanged";
                        else
                        {
                            latest=new(Guid.NewGuid().ToString("N"),revision,Path.GetRelativePath(workspace.Root,dme!).Replace('\\','/'),
                                source!,artifact,DateTimeOffset.UtcNow);
                            status="observed";
                        }
                    }
                    catch(Exception e) when(ObservationFailure(e)){status="observation_unavailable";detail=e.Message;}
                }
            }
            return JsonSerializer.Serialize(new {plan.backend,plan.profile,result=output,exitCode=exit,diagnostics=CompilerDiagnostics.Extract(output),
                buildEvidence=new {status,detail,evidence=latest,complete=false}});
        }
        finally{control.Release();}
    }

    internal async Task<string> Inspect(string? expectedBuildId,CancellationToken token)
    {
        await control.WaitAsync(token);
        try
        {
            var evidence=latest;
            if(evidence is null)return JsonSerializer.Serialize(new {status="no_observed_build",complete=false});
            if(expectedBuildId is not null&&expectedBuildId!=evidence.id)
                return JsonSerializer.Serialize(new {status="build_id_mismatch",complete=false});
            string status;
            bool? sourceMatches=null,artifactMatches=null;
            long revision=workspace.CurrentRevision;
            try
            {
                var current=await workspace.Snapshots.ObserveBuildSources(token);
                var artifact=await ObserveArtifact(workspace.FileInRoot(evidence.artifact.file,".dmb",false),token);
                sourceMatches=current.fingerprint==evidence.sourceFingerprint&&current.skippedLinks==0&&
                    Paths.Equals(Path.GetRelativePath(workspace.Root,workspace.Dme()).Replace('\\','/'),evidence.dme);
                artifactMatches=artifact is not null&&artifact.bytes==evidence.artifact.bytes&&artifact.sha256==evidence.artifact.sha256;
                status=revision!=current.revision||revision!=workspace.CurrentRevision?"changed_during_inspection":
                    sourceMatches==true&&artifactMatches==true?"observed_inputs_match":"observed_inputs_changed";
            }
            catch(Exception e) when(ObservationFailure(e)){status="observation_unavailable";}
            return JsonSerializer.Serialize(new {status,evidence,currentRevision=workspace.CurrentRevision,
                revisionMatches=evidence.revision==workspace.CurrentRevision,sourceMatches,artifactMatches,complete=false,
                coverage="Session-local observation of direct DreamMaker exit, selected source/config extension hashes and DMB bytes. Does not cover every compiler input, external dependencies, resources, compiler identity or runtime loaded bytes; not a build attestation. No disk writes."});
        }
        finally{control.Release();}
    }
}
