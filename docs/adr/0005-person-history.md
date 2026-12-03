# Each person keeps a daily history

A person's profile (`PersonProfile`) held only lifetime running totals, which could say that someone smiles
40 on average but not whether that is rising, when they are around, what they do, or who they are with. Each
reading sent to `POST /api/people/observe` (every 15 s per face) now also lands in one `PersonDay` row for
that person and local day. The row lives in the Regulars table, partition `{UserKey}|pday`, row
`{personId}|yyyyMMdd`, so Delete My Data purges it with the rest of the user's partitions. A row holds:

- **Presence**: seconds in view (the gap since their last reading this session, at most 60 s, or 15 s for the
  first), split over the 24 local hours, and the sessions they were in.
- **Readings**: that day's face and body stats, folded the same way as the profile's lifetime totals.
- **Activity**: seconds per body activity (`BodyActivity`: Still, Gesturing, Walking, …). It is counted only
  when one face and one body are in view, so the body is known to be theirs. Talking is counted too.
- **Company**: seconds in view with each other person (another reading in the same session within 30 s),
  and this person's smile meanwhile. The profile also keeps `SeenWith`, because two people in one frame
  are never the same person.

`GET /api/people/{id}/history` turns the rows into the `/people/{id}` page:
- daily trends;
- the latest day compared with the person's own previous 30 days, flagged past 1.5 standard deviations,
  15% of their mean and a per-metric minimum;
- a weekday-by-hour presence grid, streaks, the usual gap between days seen, and "overdue" past twice that gap;
- activity shares;
- the people they are with.

`GET /api/people/suggestions` lists cards that look alike (within 0.45 cosine distance), were never seen
together and are not named as two different people, so a split person can be merged in one click.
Merging folds the source's days into the target's; deleting a person deletes their days.

ADR 0004 still holds. A day is compared only on what the camera already reads (smile, mood, focus,
talking, energy, time in view), and the "usual" is the person's own, never a population norm. Fatigue and
heart rate are not turned into day-to-day insights. Retention of person days follows Delete My Data. A
retention window for them is future work.
