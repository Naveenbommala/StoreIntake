namespace StoreIntake;

public sealed class CapacityResolver
{
    private readonly Dictionary<string, StoreConfig> stores;
    private readonly Dictionary<string, CarrierConfig> carriers;
    private readonly Dictionary<string, TimeZoneInfo> zones;

    public CapacityResolver(CapacityConfig config)
    {
        stores = config.Stores.ToDictionary(s => s.StoreId, StringComparer.Ordinal);
        carriers = config.Carriers.ToDictionary(c => c.CarrierCode, StringComparer.Ordinal);
        zones = stores.Values.ToDictionary(s => s.StoreId, s => TimeZoneInfo.FindSystemTimeZoneById(s.TimeZone));
        foreach (var store in stores.Values)
        {
            if (store.Carriers.Any(c => !carriers.ContainsKey(c)))
                throw new InvalidDataException($"Unknown configured carrier at {store.StoreId}.");
            if (store.BaseSchedules.Select(s => s.EffectiveFrom).Distinct().Count() != store.BaseSchedules.Length
                || store.Overrides.Select(s => s.Date).Distinct().Count() != store.Overrides.Length
                || store.ShutOffs.Select(s => s.Date).Distinct().Count() != store.ShutOffs.Length)
                throw new InvalidDataException($"Duplicate capacity dates at {store.StoreId}.");
            if (store.BaseSchedules.Any(s => s.Days.Count != 7 || s.Days.Values.Any(c => c.MaxOrders < 0 || c.MaxItems < 0))
                || store.Overrides.Any(c => c.MaxOrders < 0 || c.MaxItems < 0))
                throw new InvalidDataException($"Invalid capacity at {store.StoreId}.");
        }
        if (carriers.Values.Any(c => c.FulfillmentBufferMinutes < 0 || c.StagingBufferMinutes < 0))
            throw new InvalidDataException("Negative carrier buffer.");
    }

    public bool HasStore(string id) => stores.ContainsKey(id);
    public StoreConfig GetStore(string id) => stores[id];

    public ResolvedCapacity Resolve(string storeId, DateOnly date)
    {
        var store = GetStore(storeId);
        var schedule = store.BaseSchedules.Where(s => s.EffectiveFrom <= date)
            .OrderByDescending(s => s.EffectiveFrom).FirstOrDefault();
        var shutOff = store.ShutOffs.SingleOrDefault(s => s.Date == date);
        if (shutOff is not null)
            return new(new(0, 0), "shut-off", shutOff.Reason, schedule?.EffectiveFrom);
        var dateOverride = store.Overrides.SingleOrDefault(s => s.Date == date);
        if (dateOverride is not null)
            return new(new(dateOverride.MaxOrders, dateOverride.MaxItems), "override", dateOverride.Reason, schedule?.EffectiveFrom);
        if (schedule is null)
            return new(new(0, 0), "base", "No effective base schedule", null);
        return new(schedule.Days[date.DayOfWeek], "base", null, schedule.EffectiveFrom);
    }

    // Known but unassigned carriers still have a calculable cutoff; report both failures if applicable.
    public CarrierDeadline? Deadline(string storeId, string carrierCode, DateOnly date)
    {
        var store = GetStore(storeId);
        if (!carriers.TryGetValue(carrierCode, out var carrier)) return null;
        var start = date.ToDateTime(carrier.PickupWindow.Start, DateTimeKind.Unspecified);
        var zone = zones[storeId];
        var cutoff = AtLocal(start.AddMinutes(-carrier.FulfillmentBufferMinutes), zone);
        var staging = AtLocal(start.AddMinutes(-carrier.StagingBufferMinutes), zone);
        return new(carrierCode, store.Carriers.Contains(carrierCode, StringComparer.Ordinal)
            && !carrier.BlackoutDates.Contains(date), cutoff, cutoff.ToUniversalTime(), staging, staging.ToUniversalTime());
    }

    private static DateTimeOffset AtLocal(DateTime local, TimeZoneInfo zone)
    {
        // A nonexistent wall time is a configuration error; ambiguous time uses the earlier instant.
        if (zone.IsInvalidTime(local)) throw new InvalidDataException($"Nonexistent local deadline {local:o} in {zone.Id}.");
        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset);
    }
}
