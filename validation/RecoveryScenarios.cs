using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using static ContractTransport;
public static class RecoveryScenarios
{
    static string Dir(){var p=Path.Combine(Path.GetTempPath(),"bridge-recovery-"+Guid.NewGuid());Directory.CreateDirectory(p);return p;}
    static readonly string Binding=new('A',64);
    static readonly string Hash=RecoveryJournal.ValueHash(JsonValue.Create(42)!);
    static void Expect(Action action,string code){try{action();throw new Exception("Expected "+code);}catch(JournalException e){Check(e.Code==code,"controlled journal diagnostic "+code);}}
    public static Task CrashWindows()
    {
        foreach(var phase in new[]{"before-send","after-send-before-ack","after-ack-before-commit"}){
            var dir=Dir();DeliveryRecord record;
            using(var journal=new RecoveryJournal(dir)){
                record=journal.Begin("mapping",Binding,Hash);
                if(phase!="before-send")record=journal.Transition("mapping",record,"submitted");
            }
            using(var reopened=new RecoveryJournal(dir)){
                record=reopened.Read("mapping",Binding)!;
                Check(record.Phase!="confirmed"&&record.ValueHash==Hash,"crash window survives with uncertain outcome "+phase);
                Expect(()=>reopened.Begin("mapping",Binding,Hash),"journal-pending");
                // A caller can resolve only after verified readback; absence of a response is never replay permission.
                record=reopened.Transition("mapping",record,"confirmed");
            }
            using(var final=new RecoveryJournal(dir))Check(final.Read("mapping",Binding)!.Phase=="confirmed","confirmation durable "+phase);
            var text=File.ReadAllText(Path.Combine(dir,"delivery-journal.json"));Check(!text.Contains("mapping")&&!text.Contains("\"42\""),"journal excludes IDs and payload");
        }
        Check(RecoveryJournal.ValueHash(JsonNode.Parse("42.0")!)==Hash,"numeric hash stable across representations");return Task.CompletedTask;
    }
    public static Task CorruptAndIncomplete()
    {
        foreach(var corruption in new[]{"truncated","checksum","oversized","temp"}){
            var dir=Dir();var file=Path.Combine(dir,"delivery-journal.json");using(var j=new RecoveryJournal(dir))j.Begin("mapping",Binding,Hash);
            if(corruption=="truncated")File.WriteAllText(file,"{");
            if(corruption=="checksum")File.WriteAllText(file,File.ReadAllText(file).Replace("intended","submitted"));
            if(corruption=="oversized")File.WriteAllText(file,new string('x',1024*1024+1));
            if(corruption=="temp")File.WriteAllText(file+".tmp","incomplete");
            using var reopened=new RecoveryJournal(dir);Expect(()=>reopened.Read("mapping",Binding),corruption=="temp"?"journal-incomplete":"journal-corrupt");
        }
        return Task.CompletedTask;
    }
    public static Task StorageAndBinding()
    {
        var dir=Dir();using(var j=new RecoveryJournal(dir))j.Begin("mapping",Binding,Hash);
        var bytes=File.ReadAllBytes(Path.Combine(dir,"delivery-journal.json"));
        using(var fail=new RecoveryJournal(dir,()=>throw new IOException("synthetic-disk-full-secret"))){var record=fail.Read("mapping",Binding)!;Expect(()=>fail.Transition("mapping",record,"submitted"),"journal-unavailable");Expect(()=>fail.Read("mapping",Binding),"journal-unavailable");}
        Check(bytes.SequenceEqual(File.ReadAllBytes(Path.Combine(dir,"delivery-journal.json"))),"disk-full preserves previous committed file");
        var ackDir=Dir();var commits=0;using(var failing=new RecoveryJournal(ackDir,()=>{if(++commits==3)throw new IOException("synthetic-disk-full-after-ack");})){
            var record=failing.Begin("mapping",Binding,Hash);record=failing.Transition("mapping",record,"submitted");Expect(()=>failing.Transition("mapping",record,"confirmed"),"journal-unavailable");
        }
        using(var reopened=new RecoveryJournal(ackDir))Check(reopened.Read("mapping",Binding)!.Phase=="submitted","acknowledged but uncommitted result still requires readback after restart");
        using var final=new RecoveryJournal(dir);Expect(()=>final.Read("mapping",new string('B',64)),"journal-config-changed");
        using var concurrent=new RecoveryJournal(dir);Expect(()=>concurrent.Read("mapping",Binding),"journal-unavailable");return Task.CompletedTask;
    }
    public static Task LegacyAndUnsentReplacement()
    {
        var dir=Dir();
        const string id="legacy";
        var key=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(id)));
        // Reproduce the published 1.2.7 wire bytes without using the new writer or DeliveryRecord.
        var oldRecords=$$$"""{"{{{key}}}":{"binding":"{{{Binding}}}","valueHash":"{{{Hash}}}","phase":"submitted","operation":"98562968-ef79-4500-8178-1da8d617d4fa","at":"2026-11-26T21:20:00+00:00","sourceObservedAt":null}}""";
        var checksum=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(oldRecords)));
        var file=Path.Combine(dir,"delivery-journal.json");
        File.WriteAllText(file,$$"""{"version":1,"checksum":"{{checksum}}","records":{{oldRecords}}}""");
        var legacy=File.ReadAllBytes(file);
        var freshHash=RecoveryJournal.ValueHash(JsonValue.Create(43)!);
        using(var failed=new RecoveryJournal(dir,()=>throw new IOException("synthetic disk full"))){
            var old=failed.Read(id,Binding)!;
            Check(old.Operation=="98562968-ef79-4500-8178-1da8d617d4fa","pinned legacy checksum loads");
            Expect(()=>failed.TryReplacePending(id,Binding,old,freshHash,false),"journal-unavailable");
        }
        Check(legacy.SequenceEqual(File.ReadAllBytes(file)),"failed recovery commit leaves the original intact");
        DeliveryRecord intent;
        using(var writer=new RecoveryJournal(dir)){
            var old=writer.Read(id,Binding)!;
            intent=writer.TryReplacePending(id,Binding,old,Hash,false)!;
            Check(intent.Operation!=old.Operation && intent.Phase=="intended","archive and replacement intent commit together");
        }
        using(var restarted=new RecoveryJournal(dir)){
            var intentAfterRestart=restarted.Read(id,Binding)!;
            var refreshed=restarted.TryReplacePending(id,Binding,intentAfterRestart,freshHash,false)!;
            Check(refreshed.Operation==intent.Operation && refreshed.ValueHash==freshHash,"unsent replacement reuses its operation with a fresh value");
            var submitted=restarted.Transition(id,refreshed,"submitted");
            Check(restarted.TryReplacePending(id,Binding,submitted,Hash,false)==null,"submitted replacement cannot be retried");
        }
        using(var final=new RecoveryJournal(dir))
            Check(final.Read(id,Binding)!.ValueHash==freshHash,"final operation stays intact");
        using(var parsed=JsonDocument.Parse(File.ReadAllText(file)))
            Check(parsed.RootElement.GetProperty("replacements").GetArrayLength()==1,"refresh does not duplicate or discard legacy evidence");
        File.WriteAllText(file,File.ReadAllText(file).Replace("98562968-ef79-4500-8178-1da8d617d4fa","98562968-ef79-4500-8178-1da8d617d4fb"));
        using(var tampered=new RecoveryJournal(dir))Expect(()=>tampered.Read(id,Binding),"journal-corrupt");
        return Task.CompletedTask;
    }
    static async Task Rejected(Task action,string message)
    {
        try{await action;throw new Exception("Expected rejection: "+message);}
        catch(UserInputException e){Check(e.Message.Contains(message),"controlled rejection: "+message);}
    }
    public static async Task RecoveryPortalSettings()
    {
        var dir=Dir(); var provider=new EphemeralDataProtectionProvider();
        var ids=Enumerable.Range(0,15).Select(_=>Guid.NewGuid().ToString()).ToArray();
        var command=Guid.NewGuid().ToString();var external=Guid.NewGuid().ToString();
        using(var store=new Store(provider,new(dir))){
            await store.Update(next=>{
                next.Source.BaseUrl="https://source.invalid";
                next.Destination.BaseUrl="https://recipient.invalid";
                foreach(var id in ids)next.Mappings.Add(new(){Id=id,Name=id,SourceObject=Guid.NewGuid().ToString(),DestinationObject=Guid.NewGuid().ToString()});
                next.Mappings.Add(new(){Id=command,WriteMode="command"});
                next.Mappings.Add(new(){Id=external,SourceKind="json"});
            });
            using var bridge=new Bridge(store){AutoRecoverTelemetryMappings=new HashSet<string>{ids[0]}};
            var before=bridge.RecoverySettings();
            Check(!before.Armed&&before.Mappings.Length==15&&before.Mappings.Count(x=>x.Selected)==1,"legacy selection is visible; commands and JSON are excluded");
            await Rejected(bridge.SaveRecoverySettings(new([command],before.Revision)),"Only existing");
            await Rejected(bridge.SaveRecoverySettings(new([external],before.Revision)),"Only existing");
            await Rejected(bridge.SaveRecoverySettings(new([ids[0],ids[0]],before.Revision)),"without duplicates");
            await bridge.SaveRecoverySettings(new(ids,before.Revision));
            var saved=bridge.RecoverySettings();
            Check(!bridge.Armed&&saved.Mappings.All(x=>x.Selected),"all 15 save in one request, without arming or starting a worker");
            await Rejected(bridge.SaveRecoverySettings(new([],before.Revision)),"changed");
            await store.Update(next=>next.Mappings[0].DestinationObject=Guid.NewGuid().ToString());
            var changed=bridge.RecoverySettings();
            Check(changed.Mappings.Count(x=>x.Selected)==14&&!changed.Mappings.Single(x=>x.Id==ids[0]).Selected,"changed target invalidates its approval");
            await Rejected(bridge.SaveRecoverySettings(new(ids,saved.Revision)),"changed");
        }
        using(var reopened=new Store(provider,new(dir))){
            using var bridge=new Bridge(reopened){AutoRecoverTelemetryMappings=new HashSet<string>{ids[0]}};
            var options=bridge.RecoverySettings();
            Check(options.Mappings.Count(x=>x.Selected)==14,"approved selections persist after process restart");
            await bridge.SaveRecoverySettings(new([],options.Revision));
            Check(bridge.RecoverySettings().Mappings.All(x=>!x.Selected),"clearing all overrides the legacy allowlist");
            await reopened.Update(next=>next.TransfersEnabled=true);
        }
        using(var reopened=new Store(provider,new(dir))){
            using var running=new Bridge(reopened);
            await Rejected(running.SaveRecoverySettings(new(ids,running.RecoverySettings().Revision)),"Pause transfers");
            Check(running.Armed&&running.RecoverySettings().Mappings.All(x=>!x.Selected),"a rejected save cannot pause or arm transfers or change permissions");
        }
    }
    public static Task ExportRedaction()
    {
        var dir=Dir();var store=new Store(new EphemeralDataProtectionProvider(),new(dir));const string canary="SENSITIVE_CANARY_credential_payload_cookie_header";
        store.Config.Source=new(){BaseUrl="https://"+canary+".invalid",Username=canary,Password=canary};
        store.Config.Mappings.Add(new(){Id=canary,Name=canary,SourceObject=canary,DestinationObject=canary,SourceValue=JsonValue.Create(canary)});
        store.Config.ExternalSources[canary]=new(){Secret=canary,Url=canary,UserAgent=canary};
        using var bridge=new Bridge(store);
        for(var i=0;i<1000;i++)bridge.Logs.Enqueue(new(DateTimeOffset.UtcNow,canary,"mapping="+canary+"; state="+canary+"; code="+canary+"; raw="+new string('x',10000)));
        var bytes=Troubleshooting.Capture(store,bridge);var text=System.Text.Encoding.UTF8.GetString(bytes);
        Check(bytes.Length<=Troubleshooting.MaximumBytes&&!text.Contains(canary)&&!text.Contains(new string('x',100)),"bounded export excludes arbitrary customer settings/messages/payload");
        using var doc=JsonDocument.Parse(bytes);Check(doc.RootElement.GetProperty("logs").GetArrayLength()==100&&doc.RootElement.GetProperty("truncated").GetProperty("logs").GetBoolean(),"bounded logs and explicit truncation");
        Check(doc.RootElement.GetProperty("config").GetProperty("mappingCount").GetInt32()==1,"useful safe config metadata retained");return Task.CompletedTask;
    }
}
