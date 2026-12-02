# Raid sign-ups

`/raids` is registered in the configured Discord guild with Administrator as the
default permission. Running it clears recent messages from the configured sign-up
channels before creating new events. Raid-Helper HTTP rejections are logged;
cleared messages are not restored.

The [Forever raid](https://worldofwarcraft.blizzard.com/en-us/news/24303009)
sign-ups are set for 19:30 `Europe/Copenhagen` and 210 minutes. A Wednesday run
targets the following Wednesday and Thursday:

- **Wednesday:** The Barrow Deeps (10 players).
- **Thursday:** Hyjal Summit (20 players), followed by Onyxia only if time allows.
  The Thursday description is a note, not a separate Onyxia sign-up.

Both sign-ups use **WoW: Forever (R)** (`wowforever`). Titles include `10m` or
`20m` before a rotating joke. Descriptions have a rotating joke followed by any
configured note. Each embed uses the corresponding image from Blizzard's raid
overview. Sizes are descriptive: sign-ups stay open and officers pick the
roster and bench. Base titles, templates, notes, and image URLs are in
`appsettings.json`; channel IDs and role mentions are configured per environment.

## Raid-Helper request settings

The client uses the [v4 create-event endpoint](https://raid-helper.xyz/documentation/api#post-event)
with the raw server key in `Authorization`. The handler selects the raid dates in
Copenhagen time and sends the same Unix timestamp string in both `date` and `time`,
so it does not depend on Raid-Helper's configured date format.

The request uses Raid-Helper's default display limit (`9999`) and sets
`lock_at_limit`, `bench_overflow`, and `queue_bench` to `false` so inherited
settings do not close sign-ups at total capacity or automatically bench or queue
people. Existing eligibility rules, role-specific limits, and deadlines still apply.

To test without clearing messages, POST the generated requests directly to the
Development guild's sign-up channels. Check `startTime` and `advancedSettings`
on the [event detail endpoint](https://raid-helper.xyz/documentation/api#get-event).
