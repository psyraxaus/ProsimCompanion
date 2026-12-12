# Airport extras hook

A hook for a service that **you** run: the app asks it for notes about an airport and the First
Officer says them after a briefing. The app ships no such service and needs none. With the
option off (the default) the app makes no request.

Code: `AirportExtrasClient` (`src/ProsimCompanion.Core/Airports/Extras`), `AirportExtrasBriefing`
(`src/ProsimCompanion.Speech/Briefings`). Settings: **Settings → Flight Deck → Briefings & LLM**,
card **Airport extras**.

## Settings (`briefing` section of `config/settings.json`)

| Setting | Default | Meaning |
|---|---|---|
| `airportExtrasEnabled` | `false` | Ask the service before a briefing. |
| `airportExtrasBaseUrl` | empty | The address of the service, `http` or `https`, e.g. `http://localhost:8765`. |
| `airportExtrasToken` | empty | Sent as a bearer token. Encrypted on disk (DPAPI), masked in a diagnostics bundle, never logged. Empty: no `Authorization` header. |
| `airportExtrasTimeoutSeconds` | `2` | The longest a briefing waits. 1 to 10. |

## Request (version 1)

```
GET {baseUrl}/v1/airport/{ICAO}?direction=departure&runway=34&stand=10B
Authorization: Bearer <token>
Accept: application/json
User-Agent: ProsimCompanion
```

| Part | Value |
|---|---|
| `{ICAO}` | The airport of the briefing, four letters or digits, upper case. |
| `direction` | `departure` or `arrival`. Always there. |
| `runway` | `34`, `04L`. Left out when the app does not know it. |
| `stand` | Letters and digits, at most 8 (`10B`, `546R`). Left out when the app does not know it. |

**Nothing else is sent**: no callsign, no route, no times, no names, no flight-plan data, no
body. The app does not follow a redirect.

When: the departure briefing while the aircraft is before taxi, and the arrival briefing. One
request for each briefing. The **Test connection** button sends one request for the origin of
the loaded flight plan (`ZZZZ` when there is none) with `direction=departure`.

## Response (version 1)

Status `200`, JSON, at most 64 KiB:

```json
{
  "version": 1,
  "items": [
    {
      "kind": "expectedRoute",
      "text": "Stand 10B normally taxis via D, A4 and A to runway 34.",
      "spoken": "Stand ten Bravo normally taxis via Delta, Alpha four and Alpha to runway three four",
      "source": "my notes"
    },
    {
      "kind": "note",
      "text": "The hold short line of runway 28 on A is far back."
    }
  ]
}
```

| Field | Rule |
|---|---|
| `version` | The number `1`. Another value: the answer is not used. |
| `items` | A list. The app uses the first **2** usable items and ignores the rest. An empty list is a good answer. |
| `kind` | `"expectedRoute"` or `"note"`. Another kind: the item is dropped. |
| `spoken` | What the First Officer says. Optional. |
| `text` | Used when there is no `spoken`. |
| `source` | Optional. Not spoken. |

What the app does with an item:

- It says `spoken`, or `text` when `spoken` is not there, **as written**. The text is never
  given to the language model.
- Plain text only. The app removes anything between `<` and `>` (markup, SSML), control
  characters and the characters `< > & { } [ ] \ | ^ ~ * _ #` and the backtick.
- At most **200 characters** after cleaning. A longer item is dropped, not cut.
- The notes are one closing part of the briefing: `From your airport notes: <item 1>. <item 2>.`

## Errors

Every failure is silence in the briefing: a timeout, a status other than `200`, an answer that
is not JSON, another version, an answer above 64 KiB, no connection. The app writes one log
line (`Airport extras LGTS departure: timeout, 0 item(s), 2003 ms`) and one session event:

`briefing.extras` `{direction, icao, status, items, ms}` - `status` is `ok`, `no-url`,
`bad-request`, `timeout`, `http-NNN`, `bad-json`, `bad-version`, `too-large` or `error`.
The event and the log line never hold the token, the address or the texts.
