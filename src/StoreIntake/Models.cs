using System.Text.Json;
using System.Text.Json.Serialization;
using System.Globalization;

namespace StoreIntake;

public sealed record Capacity(int MaxOrders, long MaxItems);
public sealed record BaseSchedule(DateOnly EffectiveFrom, Dictionary<DayOfWeek, Capacity> Days);
public sealed record DateOverride(DateOnly Date, int MaxOrders, long MaxItems, string Reason);
public sealed record ShutOff(DateOnly Date, string Reason);
public sealed record PickupWindow(TimeOnly Start, TimeOnly End);
public sealed record CarrierConfig(string CarrierCode, PickupWindow PickupWindow,
    int FulfillmentBufferMinutes, int StagingBufferMinutes, DateOnly[] BlackoutDates);
public sealed record StoreConfig(string StoreId, string TimeZone, string[] Carriers,
    BaseSchedule[] BaseSchedules, DateOverride[] Overrides, ShutOff[] ShutOffs);
public sealed record CapacityConfig(StoreConfig[] Stores, CarrierConfig[] Carriers);
public sealed record Item(string Sku, int Qty);
public sealed record OrderPayload(string StoreId, string Carrier, DateOnly ShipDate, Item[] Items);
public sealed record OrderMessage(string MessageId, string Type, string OrderId, int Version,
    DateTimeOffset SentAt, OrderPayload Payload);
public sealed record ResolvedCapacity(Capacity Limits, string Source, string? Reason,
    DateOnly? BaseEffectiveFrom);
public sealed record CarrierDeadline(string CarrierCode, bool Available,
    DateTimeOffset CutoffLocal, DateTimeOffset CutoffUtc,
    DateTimeOffset StagingDeadlineLocal, DateTimeOffset StagingDeadlineUtc);
public sealed record Load(int Orders, long Items);
public sealed record CapacityView(string StoreId, DateOnly Date, string TimeZone,
    ResolvedCapacity Resolved, Load Committed, Load Remaining, CarrierDeadline[] Carriers);
public sealed record DecisionEvent(string EventId, string Type, string MessageId, string OrderId,
    int Version, DateTimeOffset SentAt, string StoreId, DateOnly ShipDate, string Carrier,
    long RequestedItems, IReadOnlyList<string> Reasons);
public sealed record IntakeResult(string MessageId, string Status, DecisionEvent? Decision,
    IReadOnlyList<string> Errors);
public sealed record Reservation(string StoreId, DateOnly ShipDate, long Items);
public sealed record OrderState(OrderMessage LatestMessage, DecisionEvent LatestDecision,
    Reservation? ActiveReservation);
public sealed record QuarantinedMessage(string RawJson, IReadOnlyList<string> Errors);

public static class JsonData
{
    public static readonly JsonSerializerOptions Options = CreateOptions();
    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new PickupTimeConverter());
        return options;
    }
    private sealed class PickupTimeConverter : JsonConverter<TimeOnly>
    {
        public override TimeOnly Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String && TimeOnly.TryParseExact(reader.GetString(),
                new[] { "HH:mm", "HH:mm:ss" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
                return time;
            throw new JsonException("Pickup time must use HH:mm or HH:mm:ss.");
        }
        public override void Write(Utf8JsonWriter writer, TimeOnly value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString("HH:mm:ss", CultureInfo.InvariantCulture));
    }
    public static CapacityConfig ReadConfig(string path) =>
        JsonSerializer.Deserialize<CapacityConfig>(File.ReadAllText(path), Options)
        ?? throw new InvalidDataException("Missing capacity configuration.");
}
