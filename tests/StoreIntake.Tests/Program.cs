using System.Text.Json;
using StoreIntake;

var root = AppContext.BaseDirectory;
// Project-reference content is normally copied transitively; also support repository execution.
while (!File.Exists(Path.Combine(root, "data", "capacity-config.json")))
    root = Directory.GetParent(root)?.FullName ?? throw new Exception("Fixture not found");
var config = JsonData.ReadConfig(Path.Combine(root, "data", "capacity-config.json"));
var resolver = new CapacityResolver(config);
var day = new DateOnly(2026, 11, 23);
IntakeService Fresh() => new(resolver);
OrderMessage Make(string id, int qty = 1, int version = 1, string? messageId = null,
    string carrier = "PARCEL", string store = "101", DateOnly? date = null, DateTimeOffset? sent = null) =>
    new(messageId ?? $"{id}-{version}", version == 1 ? "OrderCreated" : "OrderUpdated", id, version,
        sent ?? DateTimeOffset.Parse("2026-11-22T14:00:00Z"), new(store, carrier, date ?? day, [new("sku", qty)]));
IntakeResult Send(IntakeService s, OrderMessage m) => s.ProcessJson(JsonSerializer.Serialize(m, JsonData.Options));
void Eq<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"Expected {expected}; got {actual}");
}
void Reasons(IntakeResult result, params string[] expected) =>
    Eq(string.Join(",", expected), string.Join(",", result.Decision!.Reasons));

var tests = new (string Name, Action Run)[]
{
    ("Effective schedules, override and shut-off precedence", () => {
        Eq(new Capacity(10,40), resolver.Resolve("245", new(2026,11,28)).Limits);
        Eq(new Capacity(4,10), resolver.Resolve("245", new(2026,11,30)).Limits);
        Eq(new Capacity(5,20), resolver.Resolve("101", new(2026,11,27)).Limits);
        Eq("override", resolver.Resolve("101", new(2026,11,27)).Source);
        Eq("shut-off", resolver.Resolve("245", new(2026,11,24)).Source);
        Eq(new Capacity(0,0), resolver.Resolve("245", new(2026,11,24)).Limits);
        Eq(new Capacity(0,0), resolver.Resolve("101", new(2026,11,22)).Limits);
    }),
    ("Duplicate and same-version deliveries publish once", () => {
        var s = Fresh(); var m = Make("a", 4);
        Eq("Accepted", Send(s,m).Status); Eq("Duplicate", Send(s,m).Status);
        Eq("Stale", Send(s,m with { MessageId = "another" }).Status);
        Eq(new Load(1,4), s.GetCapacity("101",day).Committed);
        Eq(1, s.GetDecisions().Length);
        Eq(true, s.Output.TryRead(out var e)); Eq("OrderAccepted",e!.Type);
        Eq(false,s.Output.TryRead(out _));
    }),
    ("Update before create and stale version", () => {
        var s = Fresh(); Eq("Accepted", Send(s,Make("a",5,2)).Status);
        Eq("Stale",Send(s,Make("a",2)).Status);
        Eq(new Load(1,5),s.GetCapacity("101",day).Committed);
        Eq(2,s.GetOrder("a")!.LatestMessage.Version);
    }),
    ("Accepted replacement and rejected update retain correct load", () => {
        var s = Fresh(); Send(s,Make("a",4)); Send(s,Make("b",5));
        Eq("Accepted",Send(s,Make("a",7,2)).Status);
        Reasons(Send(s,Make("a",8,3)),"NO_ITEM_CAPACITY");
        Eq(new Load(2,12),s.GetCapacity("101",day).Committed);
        Eq(3,s.GetOrder("a")!.LatestMessage.Version);
        Eq(7L,s.GetOrder("a")!.ActiveReservation!.Items);
        Eq("Stale",Send(s,Make("a",1,2,"stale")).Status);
    }),
    ("Cross-store/date replacement releases old load only on acceptance", () => {
        var s = Fresh(); Send(s,Make("a",4));
        Reasons(Send(s,Make("a",2,2,store:"245",date:new(2026,11,24))),"NO_ORDER_CAPACITY","NO_ITEM_CAPACITY","STORE_SHUT_OFF");
        Eq(new Load(1,4),s.GetCapacity("101",day).Committed);
        Eq("Accepted",Send(s,Make("a",3,3,store:"245",date:new(2026,11,25))).Status);
        Eq(new Load(0,0),s.GetCapacity("101",day).Committed);
        Eq(new Load(1,3),s.GetCapacity("245",new(2026,11,25)).Committed);
    }),
    ("DST, exact cutoff, local and UTC staging", () => {
        var s = Fresh(); var before = new DateOnly(2026,10,30); var after = new DateOnly(2026,11,2);
        Eq("Rejected",Send(s,Make("a",date:before,sent:DateTimeOffset.Parse("2026-10-30T15:30:00Z"))).Status);
        Eq("Accepted",Send(s,Make("b",date:after,sent:DateTimeOffset.Parse("2026-11-02T15:30:00Z"))).Status);
        var deadline = resolver.Deadline("101","PARCEL",after)!;
        Eq(TimeSpan.FromHours(-5),deadline.CutoffLocal.Offset);
        Eq(DateTimeOffset.Parse("2026-11-02T16:00:00Z"),deadline.CutoffUtc);
        Eq(DateTimeOffset.Parse("2026-11-02T16:30:00Z"),deadline.StagingDeadlineUtc);
        Eq("Accepted",Send(s,Make("c",date:after,sent:deadline.CutoffUtc)).Status);
        Reasons(Send(s,Make("d",date:after,sent:deadline.CutoffUtc.AddTicks(1))),"PAST_CUTOFF");
    }),
    ("All failing dimensions and unknown carrier", () => {
        var s = Fresh(); var closed = new DateOnly(2026,11,24);
        Reasons(Send(s,Make("a",1,carrier:"LASTMILE",store:"245",date:closed,sent:DateTimeOffset.Parse("2026-11-25T00:00:00Z"))),
            "NO_ORDER_CAPACITY","NO_ITEM_CAPACITY","CARRIER_UNAVAILABLE","PAST_CUTOFF","STORE_SHUT_OFF");
        Reasons(Send(s,Make("b",carrier:"MISSING")),"CARRIER_UNAVAILABLE");
        Reasons(Send(s,Make("c",date:new(2026,11,26))),"CARRIER_UNAVAILABLE");
    }),
    ("Concurrent orders cannot oversell either limit across carriers", () => {
        var s = Fresh();
        Parallel.For(0,100,i => Send(s,Make($"a{i}",5,carrier:i%2==0?"PARCEL":"LASTMILE")));
        Eq(new Load(2,10),s.GetCapacity("101",day).Committed);
        Eq(2,s.GetDecisions().Count(e=>e.Type=="OrderAccepted")); Eq(100,s.GetDecisions().Length);
        var t = Fresh(); Parallel.For(0,100,i => Send(t,Make($"b{i}")));
        Eq(new Load(3,3),t.GetCapacity("101",day).Committed);
    }),
    ("Concurrent duplicates commit and emit only once", () => {
        var s = Fresh(); var m = Make("a",4); Parallel.For(0,100,_=>Send(s,m));
        Eq(new Load(1,4),s.GetCapacity("101",day).Committed); Eq(1,s.GetDecisions().Length);
    }),
    ("Invalid messages quarantined without committing", () => {
        var s = Fresh(); var invalid = Send(s,Make("a",0,store:"999"));
        Eq("Invalid",invalid.Status); Eq(2,invalid.Errors.Count);
        Eq("Invalid",s.ProcessJson("{").Status); Eq(2,s.GetQuarantine().Length);
        Eq(0,s.GetDecisions().Length); Eq(new Load(0,0),s.GetCapacity("101",day).Committed);
    }),
    ("Exact fixture replay and capacity snapshot", () => {
        var s = Fresh(); using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(root,"data","order-messages.json")));
        var actual = doc.RootElement.EnumerateArray().Select(e=>s.ProcessJson(e.GetRawText())).ToArray();
        string[] statuses = ["Accepted","Duplicate","Accepted","Stale","Accepted","Rejected","Rejected","Rejected","Accepted","Rejected","Rejected","Accepted","Rejected","Accepted","Invalid","Rejected"];
        Eq(string.Join(",",statuses),string.Join(",",actual.Select(a=>a.Status)));
        Reasons(actual[5],"NO_ORDER_CAPACITY"); Reasons(actual[6],"PAST_CUTOFF");
        Reasons(actual[7],"NO_ORDER_CAPACITY","NO_ITEM_CAPACITY","STORE_SHUT_OFF");
        Reasons(actual[9],"CARRIER_UNAVAILABLE"); Reasons(actual[10],"PAST_CUTOFF");
        Reasons(actual[12],"NO_ITEM_CAPACITY"); Reasons(actual[15],"NO_ORDER_CAPACITY","NO_ITEM_CAPACITY");
        Eq(new Load(3,10),s.GetCapacity("101",day).Committed);
        Eq(new Load(0,2),s.GetCapacity("101",day).Remaining);
        Eq(13,s.GetDecisions().Length); Eq(1,s.GetQuarantine().Length);
    })
};
int failed = 0;
foreach (var (name, run) in tests)
{
    try { run(); Console.WriteLine($"PASS {name}"); }
    catch (Exception e) { failed++; Console.Error.WriteLine($"FAIL {name}: {e}"); }
}
Console.WriteLine($"{tests.Length-failed}/{tests.Length} tests passed");
return failed == 0 ? 0 : 1;
