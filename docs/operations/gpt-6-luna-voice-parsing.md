# Live and file voice parsing

Shopping lists and tasks use `gpt-6-luna` with `reasoning.effort=none`, strict JSON, `store=false` and `service_tier=fast`. Only the final transcript reaches extraction. The existing confirmation screen is the only path from suggestions to writes.

## Live dictation

Android captures mono PCM16 little endian at 24 kHz. A bounded queue sends audio over WSS during capture. The app keeps a WAV in memory for recovery. A cancellation discards it. A failed socket, queue overflow, unsupported capture rate or missing final result after eight seconds uses the existing multipart endpoint. An interrupted attempt can incur charges for both the audio already submitted and the file. Existing app versions still use multipart.

Use a Firebase bearer header on the WebSocket upgrade to `/api/v1/lists/{listId}/items/parse-voice/live` or `/api/v1/lists/{listId}/tasks/parse-voice/live`. Tasks also require URL-encoded `timeZoneId` and `now` (ISO 8601 with offset). The normal command handlers verify list type and household membership before opening an upstream connection. Each socket is limited to one turn, 30 seconds of audio and a 45-second lifetime. The upgrade limit is 12 per minute per user.

- Send binary chunks of at most 24,000 bytes. Finish with one text frame `{"type":"commit"}`.
- Each `partial` event carries the cumulative preview in `text`. Replace the previous preview. Short recordings may have no early preview.
- A `final` event carries the existing REST suggestions in `data`. An `error` event or an early disconnect signals failure.
- The API forwards audio to `gpt-live-transcribe` with Spanish and English hints, low delay and manual commit. Credentials stay on the server. No audio or transcript is added to the logs.

## Estimated cost

The following defaults are in microdollars, checked 2026-12-31. Estimates round to the nearest microdollar, with ties rounded away from zero.

| Operation | Unit | Price |
| --- | --- | --- |
| Luna Standard | 1,000 short-context tokens | input 100, cached read 10, cache write 125, output 500 |
| Luna Fast | 1,000 short-context tokens | input 200, cached read 20, cache write 250, output 1,000 |
| Live | minute of PCM sent | 17,000 |
| Mini file | 1,000 tokens | audio input 3,000, text input 1,250, text output 5,000 |

Use the returned service tier. Both `fast` and `priority` apply the configured Fast multiplier. A downgrade to `default` uses Standard. An unrecognized or missing tier on a real provider response leaves that estimate unknown. Cached reads and writes are subsets of input. Reasoning tokens are already included in output. The SDK exposes cache writes through the usage JSON. Missing cache writes contribute no separate charge. Custom models or price schedules need matching configuration.

File transcription uses the Mini audio and text breakdown even if duration is absent. Live measures bytes accepted by the upstream socket at 48,000 bytes/second, including audio sent before failure. The provider invoice is authoritative. OpenAI usage and overview metrics can estimate missing historical Mini charges from sufficient token counts at read time. Stored estimates and older voice-summary rows are preserved. Do not add voice-summary totals to operation-level usage.

## Verification and rollback

1. Run the backend suite, Android unit tests and local debug build. Use an internal release to dictate a shopping correction and a dated task. Check partial text, final suggestions, assignee, date and confirmation.
2. Cancel during capture and check that no suggestions or writes occur. Disable live transcription and check that a single file upload recovers the turn. Test an older Android client as well.
3. Check `afterCommitMs`, extraction tier and operation estimates. Live latency starts when the API reads commit. Compare with device stop-to-sheet timing to include network delay.
4. To disable streaming set `Features__LiveVoiceEnabled=false`. To request Standard set `OpenAI__ParsingServiceTier=default`. Restart only the API. The existing `Features__VoiceParsingEnabled` switch gates both transports. No database migration is needed.

See the [Realtime transcription guide](https://developers.openai.com/api/docs/guides/realtime-transcription), [Fast mode](https://developers.openai.com/api/docs/guides/fast-mode), [pricing](https://developers.openai.com/api/docs/pricing), [Mini file model](https://developers.openai.com/api/docs/models/gpt-4o-mini-transcribe) and [deprecation schedule](https://developers.openai.com/api/docs/deprecations).
