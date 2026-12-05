# Region facts: where they come from

The First Officer's cruise region facts ship in
[`src/ProsimCompanion.App/config/region-facts.json`](../../src/ProsimCompanion.App/config/region-facts.json):
509 facts for 97 countries and seas (build of 2026-12-05). This folder holds the record of
their sources.

## `region-facts.sources.json`

A JSON object that maps each fact's exact text to the English Wikipedia article it was checked
against:

```json
{
  "We're over France, the world's leading tourist destination.": "https://en.wikipedia.org/wiki/France"
}
```

- One entry per shipped fact, 509 in all.
- It holds URLs only, no quotes from the articles.
- It is documentation. The app does not read it, the installer does not ship it, and it is not
  copied to the user's config folder.
- A test (`RegionFactBankTests.ShippedFacts_EachHaveAWikipediaSource`) fails when a shipped
  fact has no entry here or an entry is not an English Wikipedia article URL.

## How the facts were built

1. The facts were written in sourced packs.
2. Every fact was checked against a quote from the cited English Wikipedia article.
3. A strict pass then went through the facts claim by claim.
4. `region-facts.json` was built from the packs, and this sources file was built with it
   (2026-12-05).

The build scripts and the quote packs are not in this repository; the owner keeps them.

## Wording and attribution

The facts are original short paraphrases in the First Officer's voice ("We're over …",
"… below us …"), two sentences at most, numbers written as words for the speech engine. They
are not copies of Wikipedia text. The article URLs are kept for attribution and so that a fact
can be checked again later.

## Adding facts

Do not edit `region-facts.json` to add your own facts. Put a pack in the folder
`%LOCALAPPDATA%\ProsimCompanion\config\region-facts.d\` (make the folder yourself):

```json
{
  "FR": ["We're over France. …"],
  "sea:North Sea": ["The North Sea below us …"]
}
```

- Same format as `region-facts.json`: a country code (`FR`, `GB`) or `sea:<name>` as the atlas
  names the sea, and a list of sentences. A name that starts with `_` is a comment.
- Every `.json` file in the folder is added after `region-facts.json`, in file-name order. A
  fact that is already there is dropped.
- The unedited `region-facts.json` then keeps getting the app's updates.

A fact proposed for the shipped file needs its entry in `region-facts.sources.json` in the same
change — the test above enforces it.
