# Dynatrace → Clientele DQL integration: test session

Read `HANDOFF.md` in full before doing anything. It has the background, the unverified assumptions, the test plan and the rules.

Non-negotiables:
- Testing tenant only. Tokens come from env vars (`DT_PLATFORM_URL`, `DT_PLATFORM_TOKEN`, `DT_CLASSIC_URL`, `DT_CLASSIC_TOKEN`); never print, log or commit them.
- `tests/api/t5_5_ingest_test_event.sh` creates real problems and alerts. Run it only after explicit user approval.
- `src/Dynatrace_Problems_Host_Enrichment.dql` and `BuildQuery()` in `src/Dynatrace_DQL_Problems_Transform.vb` must stay identical in logic, and so must `src/Dynatrace_Problem_Evidence_Events.dql` and `BuildEvidenceQuery()`. The harness writes the queries it sent to `tests/harness/last_query.dql` and `last_evidence_query.dql` for comparison. After any change, regenerate `tests/dql/T3_*.dql` and re-run the offline harness in `tests/harness/`.
- Record every result in `tests/RESULTS.md`. If T1.3 (problem ID continuity) fails, stop and ask the user.
