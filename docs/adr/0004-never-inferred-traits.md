# Some traits are never inferred from a face

Face readings already score age, presentation, mood and classical beauty (ADR 0001), and heart rate
is experimental. The next reading is the dangerous one, so the line is drawn now: no model, rule or
heuristic in this repo may guess ethnicity or race, "trustworthiness", criminality or intelligence,
sexual orientation, or health (illness, pregnancy, disability, drinking) from a face. Those
inferences have no accuracy that survives the lighting and framing of a webcam, they harm the people
in front of it, and they are not what an observer is for. The rule covers landmarks, the UI copy,
stored aggregates, journals, PDF/JSON exports and logs; the face panel says so next to the readings
(`faces-never-inferred`), and AGENTS.md repeats it so future work does not reintroduce it.
