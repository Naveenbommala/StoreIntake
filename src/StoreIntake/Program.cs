using System.Globalization;
using StoreIntake;

var builder = WebApplication.CreateBuilder(args);
var configPath = builder.Configuration["Intake:CapacityConfig"] ?? Path.Combine(AppContext.BaseDirectory, "data", "capacity-config.json");
builder.Services.AddSingleton(new CapacityResolver(JsonData.ReadConfig(configPath)));
builder.Services.AddSingleton<IntakeService>();
builder.Services.AddSingleton<ReplayState>();
builder.Services.AddHostedService<DecisionWorker>();
builder.Services.AddHostedService<IntakeWorker>();
var app = builder.Build();

app.MapGet("/stores/{storeId}/capacity/{date}", (string storeId, string date, CapacityResolver resolver, IntakeService intake) =>
{
    if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var shipDate))
        return Results.BadRequest(new { error = "Date must use yyyy-MM-dd" });
    if (!resolver.HasStore(storeId)) return Results.NotFound(new { error = "Unknown store" });
    return Results.Ok(intake.GetCapacity(storeId, shipDate));
});
app.MapGet("/replay", (ReplayState state) => Results.Ok(new { status = state.Status }));
app.MapGet("/decisions", (IntakeService intake) => Results.Ok(intake.GetDecisions()));
app.Run();
