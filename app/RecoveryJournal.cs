using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

public sealed record DeliveryRecord(string Binding, string ValueHash, string Phase, string Operation, DateTimeOffset At,DateTimeOffset? SourceObservedAt=null);
public sealed record RecoveryReplacement(string MappingKey, DeliveryRecord Unconfirmed, string ReplacementOperation, DateTimeOffset At, bool CurrentReadbackMatched);
public sealed class JournalException(string code) : Exception(code), ISafeError { public string Code { get; }=code; public string SafeMessage => "Recovery journal requires attention before transfers can continue."; }

// Current delivery records and bounded supersession evidence. No values or credentials.
public sealed class RecoveryJournal : IDisposable
{
    const int Limit=1024*1024, MaxRecords=4096, MaxReplacements=1024;
    readonly object gate=new(); readonly string file; readonly Action? beforeCommit;
    FileStream? lease; Dictionary<string,DeliveryRecord> records=[]; List<RecoveryReplacement> replacements=[]; string? fault;
    static readonly JsonSerializerOptions json=new(JsonSerializerDefaults.Web);
    sealed record Envelope(int Version,string Checksum,Dictionary<string,DeliveryRecord> Records,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        List<RecoveryReplacement>? Replacements = null);
    static string Checksum(Dictionary<string,DeliveryRecord> records,List<RecoveryReplacement>? replacements) =>
        Digest(replacements == null ? JsonSerializer.SerializeToUtf8Bytes(records,json)
            : JsonSerializer.SerializeToUtf8Bytes(new { records, replacements },json));
    static bool ValidRecord(DeliveryRecord r) => Hex(r.Binding) && Hex(r.ValueHash)
        && r.Phase is "intended" or "submitted" or "confirmed" && Guid.TryParse(r.Operation,out _);
    public RecoveryJournal(string directory,Action? beforeCommit=null)
    {
        file=Path.Combine(directory,"delivery-journal.json");this.beforeCommit=beforeCommit;
        try
        {
            lease=new FileStream(file+".lock",FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
            if(File.Exists(file+".tmp"))throw new JournalException("journal-incomplete");
            if(!File.Exists(file))return;
            if(new FileInfo(file).Length>Limit)throw new JournalException("journal-corrupt");
            var e=JsonSerializer.Deserialize<Envelope>(File.ReadAllBytes(file),json);
            if(e==null||e.Version is not (1 or 2)||e.Records==null||e.Records.Count>MaxRecords||
                (e.Version==2)!=(e.Replacements!=null)||
                e.Checksum!=Checksum(e.Records,e.Replacements)||
                e.Records.Any(p=>!Hex(p.Key)||p.Value==null||!ValidRecord(p.Value))||
                (e.Replacements is {} saved && (saved.Count>MaxReplacements ||
                    saved.Any(r=>r==null||!Hex(r.MappingKey)||!e.Records.ContainsKey(r.MappingKey)||r.Unconfirmed==null||
                        !ValidRecord(r.Unconfirmed)||r.Unconfirmed.Phase=="confirmed"||!Guid.TryParse(r.ReplacementOperation,out _))||
                    saved.Select(r=>r.ReplacementOperation).Distinct().Count()!=saved.Count)))
                throw new JournalException("journal-corrupt");
            records=e.Records;
            replacements=e.Replacements??[];
        }
        catch(Exception e){fault=e is JournalException j?j.Code:e is JsonException?"journal-corrupt":"journal-unavailable";}
    }
    static bool Hex(string? s)=>s?.Length==64&&s.All(Uri.IsHexDigit);
    static string Digest(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
    public static string ValueHash(JsonNode value)
    {
        // Normalize numeric representations across source and recipient JSON serializers.
        var raw=value.ToJsonString();
        if(decimal.TryParse(raw,System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.InvariantCulture,out var n))raw=n.ToString("G29",System.Globalization.CultureInfo.InvariantCulture);
        return Digest(Encoding.UTF8.GetBytes(raw));
    }
    static string Key(string id)=>Digest(Encoding.UTF8.GetBytes(id));
    public static string Binding(Store store,Mapping m,string source,string destination)
    {
        var dst=store.Get(Store.DestinationSide(m));var src=store.Config.Source;
        object? external=null;
        if(m.SourceKind=="json"){
            var e=store.Config.ExternalSources[m.ExternalSourceId];
            external=new{Url=store.ExternalUrl(e),e.ValuePointer,e.TimestampPointer,e.UnitPointer,e.InputUnit,e.OutputUnit,e.UnitAliasConfirmed,e.ValueType,e.MaxAgeSeconds,e.QualityPointer,e.ReliableQualityValue,e.AuthMode,e.AuthHeader};
        }
        return Digest(JsonSerializer.SerializeToUtf8Bytes(new{m.SourceKind,source,destination,m.SourceAttribute,m.DestinationAttribute,m.WriteMode,m.CommandId,m.CommandPriority,
            destinationOrigin=dst.BaseUrl.TrimEnd('/').ToLowerInvariant(),dst.ApiVersion,destinationUser=dst.Username,
            sourceOrigin=m.SourceKind=="metasys"?src.BaseUrl.TrimEnd('/').ToLowerInvariant():"",sourceUser=m.SourceKind=="metasys"?src.Username:"",external},json));
    }
    void Ready(){if(fault!=null)throw new JournalException(fault);}
    public DeliveryRecord? Read(string id,string binding)
    {
        lock(gate){Ready();var record=records.GetValueOrDefault(Key(id));if(record!=null&&record.Binding!=binding)throw new JournalException("journal-config-changed");return record;}
    }
    public DeliveryRecord Begin(string id,string binding,string hash,DateTimeOffset? sourceObservedAt=null)
    {
        lock(gate){Ready();var prior=Read(id,binding);if(prior!=null&&prior.Phase!="confirmed")throw new JournalException("journal-pending");
            var next=new DeliveryRecord(binding,hash,"intended",Guid.NewGuid().ToString(),DateTimeOffset.UtcNow,sourceObservedAt);Save(id,next);return next;}
    }
    // The prior ambiguity and successor are committed atomically before any new PATCH.
    // A submitted replacement is never superseded again. An intended replacement can be
    // refreshed after a crash: the worker cannot dispatch it before saving "submitted".
    public DeliveryRecord? TryReplacePending(string id,string binding,DeliveryRecord expected,string currentHash,bool currentReadbackMatched)
    {
        lock(gate){
            var key=Key(id);
            if(Read(id,binding)!=expected||expected.Phase=="confirmed")return null;
            if(replacements.Any(r=>r.ReplacementOperation==expected.Operation)){
                if(expected.Phase!="intended")return null;
                var refreshed=expected with { ValueHash=currentHash, Phase=currentReadbackMatched?"confirmed":"intended",
                    At=DateTimeOffset.UtcNow };
                Save(id,refreshed);
                return refreshed;
            }
            if(replacements.Count>=MaxReplacements)return null;
            var next=new DeliveryRecord(binding,currentHash,currentReadbackMatched?"confirmed":"intended",Guid.NewGuid().ToString(),DateTimeOffset.UtcNow);
            var archive=new List<RecoveryReplacement>(replacements){new(key,expected,next.Operation,next.At,currentReadbackMatched)};
            return Save(id,next,archive) ? next : null;
        }
    }
    public DeliveryRecord Transition(string id,DeliveryRecord record,string phase)
    {
        lock(gate){Ready();var current=Read(id,record.Binding);if(current!=record||!(phase=="submitted"&&record.Phase=="intended"||phase=="confirmed"&&record.Phase is "intended" or "submitted"))throw new JournalException("journal-transition");
            var next=record with{Phase=phase,At=DateTimeOffset.UtcNow};Save(id,next);return next;}
    }
    bool Save(string id,DeliveryRecord record,List<RecoveryReplacement>? archive=null)
    {
        try{
            var next=new Dictionary<string,DeliveryRecord>(records){[Key(id)]=record};
            if(next.Count>MaxRecords)throw new JournalException("journal-capacity");
            var history=archive??replacements;
            var persisted=history.Count==0?null:history;
            var bytes=JsonSerializer.SerializeToUtf8Bytes(new Envelope(persisted==null?1:2,Checksum(next,persisted),next,persisted),json);
            if(archive!=null && bytes.Length>Limit-64*1024)return false;
            if(bytes.Length>Limit)throw new JournalException("journal-capacity");
            beforeCommit?.Invoke();
            using(var stream=new FileStream(file+".tmp",FileMode.CreateNew,FileAccess.Write,FileShare.None,4096,FileOptions.WriteThrough)){stream.Write(bytes);stream.Flush(true);}
            if(File.Exists(file))File.Replace(file+".tmp",file,null);else File.Move(file+".tmp",file);
            records=next;
            replacements=history;
            return true;
        }catch(Exception e){fault=e is JournalException j?j.Code:"journal-unavailable";throw new JournalException(fault);}
    }
    public object Summary(){lock(gate)return new{schemaVersion=replacements.Count==0?1:2,available=fault==null,code=fault??"none",records=records.Count,pending=records.Count(x=>x.Value.Phase!="confirmed"),maximumBytes=Limit,maximumRecords=MaxRecords,superseded=replacements.Count};}
    public void Dispose(){lease?.Dispose();lease=null;}
}
