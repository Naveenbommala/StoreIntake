using System.Text.Json;
using System.Threading.Channels;
using System.Text.RegularExpressions;

namespace StoreIntake;

public sealed class IntakeService(CapacityResolver resolver)
{
    // All mutations and capacity reads share this gate. A store/date move is atomic too.
    private readonly object gate = new();
    private readonly Dictionary<string, OrderState> orders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IntakeResult> receipts = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Store, DateOnly Date), Capacity> loads = new();
    private readonly List<DecisionEvent> decisions = [];
    private readonly List<QuarantinedMessage> quarantine = [];
    private readonly Channel<DecisionEvent> output = Channel.CreateUnbounded<DecisionEvent>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false, AllowSynchronousContinuations = false });
    public ChannelReader<DecisionEvent> Output => output.Reader;

    public IntakeResult ProcessJson(string raw)
    {
        OrderMessage? message;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            message = doc.RootElement.Deserialize<OrderMessage>(JsonData.Options);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("sentAt", out var stamp) ||
                stamp.ValueKind != JsonValueKind.String ||
                !Regex.IsMatch(stamp.GetString()!, @"(?:Z|[+-]\d{2}:\d{2})$", RegexOptions.IgnoreCase))
                return Quarantine(raw, message?.MessageId, ["sentAt must include an explicit UTC offset"]);
        }
        catch (JsonException)
        {
            return Quarantine(raw, null, ["Invalid message JSON or field type"]);
        }
        var errors = Validate(message);
        if (errors.Count > 0) return Quarantine(raw, message?.MessageId, errors);
        return ProcessValid(message!);
    }

    private List<string> Validate(OrderMessage? m)
    {
        List<string> errors = [];
        if (m is null) return ["Missing message"];
        if (string.IsNullOrWhiteSpace(m.MessageId)) errors.Add("Missing messageId");
        if (string.IsNullOrWhiteSpace(m.OrderId)) errors.Add("Missing orderId");
        if (m.Version <= 0) errors.Add("Version must be positive");
        if (m.Type is not ("OrderCreated" or "OrderUpdated")) errors.Add("Unsupported message type");
        if (m.Payload is null) { errors.Add("Missing payload"); return errors; }
        var p = m.Payload;
        if (string.IsNullOrWhiteSpace(p.StoreId) || !resolver.HasStore(p.StoreId)) errors.Add("Unknown store");
        if (string.IsNullOrWhiteSpace(p.Carrier)) errors.Add("Missing carrier");
        if (p.ShipDate == default) errors.Add("Missing ship date");
        if (p.Items is null || p.Items.Length == 0 || p.Items.Any(i => i is null || string.IsNullOrWhiteSpace(i.Sku) || i.Qty <= 0))
            errors.Add("Items require a SKU and positive quantity");
        return errors;
    }

    private IntakeResult Quarantine(string raw, string? messageId, IReadOnlyList<string> errors)
    {
        lock (gate) quarantine.Add(new(raw, errors));
        return new(messageId ?? "(unknown)", "Invalid", null, errors);
    }

    private IntakeResult ProcessValid(OrderMessage m)
    {
        lock (gate)
        {
            if (receipts.TryGetValue(m.MessageId, out var prior))
                return new(m.MessageId, "Duplicate", prior.Decision, []);
            orders.TryGetValue(m.OrderId, out var old);
            if (old is not null && m.Version <= old.LatestMessage.Version)
            {
                var stale = new IntakeResult(m.MessageId, "Stale", null, []);
                receipts.Add(m.MessageId, stale);
                return stale;
            }

            var p = m.Payload;
            var key = (p.StoreId, p.ShipDate);
            long items = p.Items.Sum(i => (long)i.Qty);
            var capacity = resolver.Resolve(p.StoreId, p.ShipDate);
            var deadline = resolver.Deadline(p.StoreId, p.Carrier, p.ShipDate);
            var used = GetLoad(key);
            var previous = old?.ActiveReservation;
            // An update replacing its own reservation must not count itself twice.
            if (previous is not null && previous.StoreId == p.StoreId && previous.ShipDate == p.ShipDate)
                used = new(used.MaxOrders - 1, used.MaxItems - previous.Items);

            List<string> reasons = [];
            if (used.MaxOrders >= capacity.Limits.MaxOrders) reasons.Add("NO_ORDER_CAPACITY");
            if (items > capacity.Limits.MaxItems - used.MaxItems) reasons.Add("NO_ITEM_CAPACITY");
            if (deadline is null || !deadline.Available) reasons.Add("CARRIER_UNAVAILABLE");
            if (deadline is not null && m.SentAt > deadline.CutoffUtc) reasons.Add("PAST_CUTOFF");
            if (capacity.Source == "shut-off") reasons.Add("STORE_SHUT_OFF");

            bool accepted = reasons.Count == 0;
            var decision = new DecisionEvent(m.MessageId, accepted ? "OrderAccepted" : "OrderRejected",
                m.MessageId, m.OrderId, m.Version, m.SentAt, p.StoreId, p.ShipDate, p.Carrier, items, reasons.AsReadOnly());
            var active = previous;
            if (accepted)
            {
                if (previous is not null)
                {
                    var oldKey = (previous.StoreId, previous.ShipDate);
                    var oldLoad = GetLoad(oldKey);
                    loads[oldKey] = new(oldLoad.MaxOrders - 1, oldLoad.MaxItems - previous.Items);
                }
                var current = GetLoad(key);
                loads[key] = new(current.MaxOrders + 1, current.MaxItems + items);
                active = new(p.StoreId, p.ShipDate, items);
            }
            orders[m.OrderId] = new(m, decision, active);
            var result = new IntakeResult(m.MessageId, accepted ? "Accepted" : "Rejected", decision, []);
            receipts.Add(m.MessageId, result);
            decisions.Add(decision);
            // Unbounded, never-completed in-memory channel: no I/O or await within the lock.
            output.Writer.TryWrite(decision);
            return result;
        }
    }

    private Capacity GetLoad((string Store, DateOnly Date) key) => loads.GetValueOrDefault(key) ?? new(0, 0);

    public CapacityView GetCapacity(string storeId, DateOnly date)
    {
        lock (gate)
        {
            var resolved = resolver.Resolve(storeId, date);
            var committed = GetLoad((storeId, date));
            var store = resolver.GetStore(storeId);
            return new(storeId, date, store.TimeZone, resolved, new(committed.MaxOrders, committed.MaxItems),
                new(Math.Max(0, resolved.Limits.MaxOrders - committed.MaxOrders),
                    Math.Max(0, resolved.Limits.MaxItems - committed.MaxItems)),
                store.Carriers.Select(c => resolver.Deadline(storeId, c, date)!).ToArray());
        }
    }

    public DecisionEvent[] GetDecisions() { lock (gate) return decisions.ToArray(); }
    public QuarantinedMessage[] GetQuarantine() { lock (gate) return quarantine.ToArray(); }
    public OrderState? GetOrder(string id) { lock (gate) return orders.GetValueOrDefault(id); }
}
