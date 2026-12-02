# Repository guidance

- Target .NET 10 and C#. Keep the solution runnable locally with no cloud subscription.
- Preserve provided JSON fixtures. Replay in arrival order by default.
- Never split capacity by carrier. Evaluate all computable failing reasons.
- Use `sentAt` and the store's local ship date, not machine time.
- Protect order version, inbox, reservation and decision publication as one state transition.
- Keep the implementation small. Document open product assumptions and do not claim tests were run unless executed.
- Build with `dotnet build StoreIntake.slnx`; run the regression executable with `dotnet run --project tests/StoreIntake.Tests`.
