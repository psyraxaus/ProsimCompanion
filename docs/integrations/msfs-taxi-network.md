# MSFS taxi network (facility data)

The taxiways and runways of an airport, read from the simulator over SimConnect facility data
(2026-12-13). Source of the facts: the data spike of 2026-12-12 (`tools/TaxiProbe` on the local
branch `spike/taxi-data`) on MSFS 2024 "SunRise 12.2" (SimConnect 12.2) with EFHK, LGTS and EGLL.
Not tested: MSFS 2020, third-party sceneries.

## Code

| What | Where |
|---|---|
| Definitions and row structs | `src/ProsimCompanion.Sim/Facilities/TaxiFacilityRows.cs` |
| Requests, one per list | `src/ProsimCompanion.Sim/Facilities/TaxiFacilityService.cs` (+ `SimConnectService.RequestTaxiFacility`) |
| The network (pure) | `src/ProsimCompanion.Core/Airports/Taxi/AirportTaxiNetwork.cs` |
| Cache per ICAO, event | `src/ProsimCompanion.Core/Airports/Taxi/TaxiNetworkCatalog.cs` |
| When it loads | `src/ProsimCompanion.Core/Airports/Taxi/TaxiNetworkLoader.cs` |
| Test fixtures | `tests/ProsimCompanion.Core.Tests/Airports/Fixtures/taxi-{EFHK,LGTS,EGLL}.json` |

## When the simulator is asked

Only while a registered `ITaxiNetworkNeed` is true (an option that uses the network is on).
Then: the origin on the ground before departure, the destination from the top-of-descent call.
With no need, nothing is sent: the definitions too are registered with the first request, not at
connect. One airport is asked once per app run (cache); a miss is not kept.

## Definitions: one per list

`runways` (with PRIMARY_THRESHOLD / SECONDARY_THRESHOLD), `runwaysPlain` (the fallback when the
simulator refuses the nesting), `taxiPoints`, `taxiPaths`, `taxiNames`. A field name the
simulator refuses costs that one list for the session; the others load. Every definition opens
with the AIRPORT header of the parking definition (`LATITUDE, LONGITUDE, ALTITUDE,
N_TAXI_PARKINGS, N_JETWAYS`) because the managed wrapper maps one struct per facility data type.
Only fields that are on the MSFS 2020 and the MSFS 2024 "SimConnect_AddToFacilityDefinition"
page, and that the probe used.

Request and definition ids start at `0x5000_0000` (parkings: `0x4000_0000`).

## What the simulator showed (the SDK page does not say this)

- List items are **0-based**. `START` / `END` of a path are indexes into the TAXI_POINT list.
  `END` of a type 3 (PARKING) path is an index into the TAXI_PARKING list.
- `NAME_INDEX` is an index into TAXI_NAME. Index 0 is the empty name.
- **MSFS 2024 sceneries store taxiways as path type 4 (PATH), not type 1 (TAXI).** EFHK: 2394
  PATH, 1 TAXI. EGLL: 5453 PATH, 17 TAXI. LGTS: 581 TAXI, no PATH. Both types are taxiways.
- `RUNWAY_NUMBER` / `RUNWAY_DESIGNATOR` are good on type 2 (RUNWAY) paths only. Other types
  hold rubbish (EFHK PATH rows say "16" and "34"; an EGLL CLOSED row says 959447040).
- Type 5 (CLOSED) paths exist (EGLL: 36). They are skipped. A taxiway closed by NOTAM is not in
  the data.
- A hold-short point is TAXI_POINT type 5 (HOLD_SHORT_NO_DRAW) only: EFHK 36, LGTS 17, EGLL 44.
- `BIAS_X` is metres east and `BIAS_Z` metres north of the airport reference point (the rule of
  the parking reader).
- RUNWAY `LATITUDE` / `LONGITUDE` are the centre. The primary end is half a `LENGTH` behind the
  centre along `HEADING` (true). `LENGTH` includes the displaced thresholds.
- Threshold rows follow their runway row, primary first. Displaced: EFHK 04R 309 m, EFHK 22R
  60 m, EGLL 09R 308 m.

## Counts (the tests hold these)

| Airport | Runways | Taxi points | Taxi paths | Taxiway edges | Runway edges | Taxiway names | Hold-shorts |
|---|---|---|---|---|---|---|---|
| EFHK | 3 | 2284 | 2674 | 2395 | 43 | 69 | 36 |
| LGTS | 2 | 562 | 667 | 581 | 36 | 18 | 17 |
| EGLL | 2 | 5399 | 6043 | 5470 | 44 | 91 | 44 |

## Limits

- The scenery's names are what SayIntentions' ATC uses, with exceptions: SayIntentions said
  "PG" at EFHK on 2026-12-12 and the scenery has no taxiway of that name.
- Near a runway crossing the exit list can be incomplete (LGTS A4 is not joined to runway 16).

## Event

`taxi.network-loaded` `{icao, runways, points, paths, names, ms, refusedLists}` - once per
airport load. `paths` and `names` are the rows received (every path type; the empty name too).
