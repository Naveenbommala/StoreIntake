# AI usage and verification

## Input and key prompts

The user supplied the assessment instructions and both JSON fixtures, and explicitly stated .NET 10, no Azure access, reasonable documented assumptions, and AI artifacts. The original assessment is included in `assessment-context.md`.

The following are summaries of the key design tasks used during this ChatGPT-assisted implementation, not verbatim additional user messages:

1. Build a small local .NET 10 intake service, API, tests and README from the supplied assessment and JSON data.
2. Make duplicate deliveries, stale versions, capacity reservations, cross-store updates and decision events safe under concurrent processing; preserve deterministic fixture replay.
3. Resolve store-local cutoffs and staging deadlines using the actual time zone and ship date, including DST changes.
4. Evaluate every supplied message independently; document assumptions and a written Azure architecture with rejected alternatives.

## What AI helped with

ChatGPT generated the C# project, domain models, resolver, synchronized state machine, background services, HTTP endpoints, regression tests, README, and fixture verification script. It also identified the competing interpretations for updates, late arrivals and invalid messages. The repository commit history is AI-generated, organized by implementation stage, not a claim of independent human work.

## Corrections and limitations

- Initial implementation used the default `TimeOnly` JSON conversion. The fixture uses `HH:mm`; an explicit converter was added to avoid relying on default parsing of this shorter format.
- Initial API reused `Capacity` fields for committed load; changed the public shape to `orders` and `items` to avoid suggesting that committed values are limits.
- No C# runtime was available in the authoring environment. The .NET install URL could not be resolved; compilation and regression execution were not possible. No claim is made that C# tests pass.
- No external production load, integration, or Azure tests were run. In-memory restart behavior, no backpressure and global write serialization are deliberate limitations.

## Verification performed / remaining

- Executed `python3 ai/verify-fixtures.py`: all 16 status/reason expectations matched using an independent Python model with `zoneinfo`; store 101 on November 23 had 3 orders / 10 items committed.
- Reviewed the source and test scenarios against the supplied rules. This is not a compiler or runtime check.
- Before submission, install .NET 10, build the solution, run the C# regression executable, and exercise the capacity and decision endpoints. Inspect any errors rather than treating the Python oracle as proof that the C# implementation works.
