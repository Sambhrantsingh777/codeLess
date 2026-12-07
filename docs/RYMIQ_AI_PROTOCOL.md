# Rymiq AI for codeLess — client protocol (v1)

The public, client-facing contract between codeLess and the optional Rymiq AI service. Routing, model
choice, prompts, quotas, prices and token signing all live on the server and are deliberately not described
here; the IDE only ever sends a tier name and the user's own token.

Production API base: `https://backend-savabot.savatarr.com` (all API paths below are under `/api/ide`). The sign-in, account and billing pages are on `https://rymiqai.savatarr.com`, whose own `/api` path serves the web app, not the API.

## 0. Principles

1. **BYOK stays free and never touches this service.** Keys go straight from the IDE to the provider (or to
   local Ollama). Rymiq AI is an optional, signed-in, metered service.
2. **The client chooses a tier, never a model.** Tiers are `economy`, `balanced`, `high-thinking`. The server
   picks the model; a modified client cannot change that.
3. **Everything shown about plans, usage and tiers comes from `GET /me`.** The client hard-codes nothing but
   the three tier ids and their fallback labels.

## 1. Sign-in (browser handoff with PKCE, Cursor-style)

```
IDE                                   API                                  Browser (rymiqai.savatarr.com)
 | verifier = random(48B) b64url       |                                      |
 | challenge = b64url(sha256(verifier))|                                      |
 |-- POST /auth/start ---------------->|  creates request (short-lived)       |
 |<- {request_id, user_code, login_url}|                                      |
 | shows "Approve in your browser;     |                                      |
 |  if it asks for a code: KQ7M-4HXT"  |                                      |
 |-- open login_url in default browser ------------------------------------->|  /ide-login?request=<id>
 |                                     |<- GET /auth/request/{id} (user JWT) -|  (log in / sign up first)
 |                                     |<- POST /auth/approve (user JWT) -----|  same network: one click;
 |                                     |    {request_id, user_code?}          |  else user TYPES the IDE's code
 |-- POST /auth/poll {id, verifier} -->|  sha256(verifier)==challenge?        |
 |<- {access_token, refresh_token,...} |  one-shot: request consumed          |
```

### `POST /auth/start` (no auth; rate limited)
Request:
```json
{"code_challenge": "<b64url sha256>", "code_challenge_method": "S256",
 "client": {"name": "codeLess", "version": "3.5.0", "platform": "macos-arm64", "device_name": "My MacBook"}}
```
Response 200:
```json
{"request_id": "<43-char urlsafe>", "user_code": "KQ7M-4HXT", "login_url": "https://rymiqai.savatarr.com/ide-login?request=<request_id>",
 "poll_interval": 2, "expires_in": 600}
```
`user_code` is shown **only in the IDE** (with a "Copy code" button). The browser never receives it. When the
browser is on the network that started the sign-in (the usual case: IDE and browser on one computer) the approve
page is a single **Authorize** click; from any other network the user must type the code, so a sign-in link someone
else started and forwarded cannot be approved by clicking alone.

### Browser side (customer JWT in `x-auth-token`)
- `GET /auth/request/{request_id}` → `{"request_id", "client": {...}, "status": "pending|approved|denied|consumed|expired",
  "same_network": bool, "code_required": bool, "created_at", "expires_at"}` (404 if unknown/expired). It does **not** return `user_code`.
  `client` is self-reported by the device and unverified; the page labels it "as reported".
- `POST /auth/approve` `{"request_id", "user_code"}` → `{"ok": true}`. `user_code` may be empty when
  `code_required` is false (same network); a code that is sent is always checked, ignoring case, spaces and `-`. Errors: 400 `invalid_user_code` (with `"attempts_left": n`); the 5th wrong code ends the request → 410
  `too_many_attempts` (status becomes `denied`, so the IDE's poll gets 403 `denied`); 409 `not_pending`; 403
  `account_suspended`; 403 `signups_closed` (new sign-ups paused). Binds the request to the user (workspace owner
  resolved server-side).
- `POST /auth/deny` `{"request_id"}` → `{"ok": true}` (no code needed).

### `POST /auth/poll` (no auth; per request at most one poll per `poll_interval`)
Request `{"request_id", "code_verifier"}`. Responses:
| HTTP | body | meaning |
|---|---|---|
| 200 | token response (below) | approved; the request is consumed (second poll → 410) |
| 202 | `{"status":"pending"}` | keep polling |
| 429 | `{"status":"slow_down"}` | polled faster than `poll_interval` |
| 403 | `{"status":"denied"}` | user clicked Deny |
| 410 | `{"status":"expired"}` | expired or already consumed |
| 400 | `{"status":"invalid_verifier"}` | verifier mismatch — the request is burned |

Token response:
```json
{"token_type": "Bearer", "access_token": "<JWT>", "expires_in": <seconds>,
 "refresh_token": "rrt_<64 urlsafe>", "refresh_expires_in": <seconds>,
 "session_id": "<id>", "user": {"id", "email", "name"}}
```

### `POST /auth/refresh` (no auth) `{"refresh_token"}` → token response (new access **and** new refresh token)
- Refresh tokens rotate on every use. Presenting an already-rotated refresh token revokes the whole session
  (theft detection) → 401 `{"error":{"code":"session_revoked"}}`.
- Lost-response retry: the refresh token replaced by the *latest* refresh, presented again shortly afterwards (within
  30 s, from the same network), gets a fresh pair instead of counting as reuse. The client does not rely on this: it
  still serializes refreshes across processes (below).
- Sessions have server-defined idle and absolute lifetimes → 401 `session_expired`.
- The session is revoked (401 `session_revoked`) when the user's password is reset or changed, they log out everywhere
  on the web, or they leave the workspace the device signed in to. The client then says "Signed out of Rymiq AI
  because your password or session changed on the web".
- Only a JSON error body with `session_revoked`, `session_expired`, `invalid_token` or `invalid_grant` ends the
  session in the client. Any other 401 / non-JSON answer (proxy, captive portal) or network error is treated as
  transient: the client keeps its tokens and reports that it cannot reach Rymiq AI.
- Several IDE processes of the same user share one stored session. The client serializes "read store → refresh →
  save" across processes (named mutex on Windows, lock file on macOS/Linux) and adopts a still-valid access token or
  a newer refresh token written by another process instead of presenting a rotated one.

`/auth/start`, `/auth/poll` and `/auth/refresh` are rate limited per IP → 429 `rate_limited` in the error shape of §4,
with a `Retry-After` header.

### `POST /auth/logout` (Bearer) → `{"ok": true}`; revokes the session.

### Access token
Short-lived bearer token (`expires_in` seconds); opaque to the client. Send as
`Authorization: Bearer <access_token>` and refresh before it expires. Every request re-checks server-side that the
session is still valid. The client only sends a token to the base URL it was issued by.

## 2. Account

### `GET /me` (Bearer)
```json
{"user": {"id", "email", "name"},
 "plan": {"id": "<plan-id>", "label": "<Plan label>", "effective_id": "<plan-id>", "period_start": "...", "period_end": "...",
          "expires_at": "...", "status": "active|grace|<server-defined>"},
 "usage": {
   "credits": {"used_micros": <integer>, "included_micros": <integer>},
   "autocomplete": {"used": <integer>, "limit": null},
   "economy": {"used": <integer>, "limit": <integer or null>},
   "balanced": {"used": <integer>}, "high_thinking": {"used": <integer>},
   "daily_unlimited": {"used_micros": <integer>, "limit_micros": <integer or null>, "resets_at": "<ISO 8601 UTC>"}},
 "models": [
   {"id": "economy", "label": "Economy", "description": "<server-provided text>", "available": true},
   {"id": "balanced", "label": "Balanced", "description": "<server-provided text>", "available": true},
   {"id": "high-thinking", "label": "High Thinking", "description": "<server-provided text>", "available": true}],
 "features": {"autocomplete": true, "premium_models": false},
 "limits": {"max_input_tokens": <integer>, "requests_per_minute": <integer>, "concurrent_streams": <integer>,
            "daily_unlimited_cost_micros": <integer>},
 "suspended": false,
 "urls": {"billing": "https://rymiqai.savatarr.com/#ide", "dashboard": "https://rymiqai.savatarr.com/#ide"}}
```
`limit: null` means unlimited (fair-use limits still apply). All numbers above are placeholders; the real values
are whatever the server returns. `effective_id` is the plan whose benefits currently apply (it can differ from `id`
while a lapsed plan is in `grace`). `daily_unlimited` is today's fair-use spend on unlimited usage
(`limit_micros: null` = no daily cap); past the cap those requests answer 429 `fair_use_limit` until `resets_at`. The
client shows it as "Today's fair use: X%". `effective_id`, `expires_at`, `daily_unlimited`,
`daily_unlimited_cost_micros` and `suspended` are optional; clients must tolerate their absence. Server-supplied URLs (`login_url`, `billing`, `dashboard`, `upgrade_url`) are only
opened when they are https and point to the base URL's host or its parent domain (and subdomains).

## 3. AI endpoints

Common headers: `Authorization: Bearer …`, `X-Rymiq-Client: codeLess/<version> (<platform>)`,
optional `X-Request-Id` (≤ 64 chars, echoed back).

### 3.1 `POST /v1/chat/completions` — OpenAI-compatible chat (chat, agent, inline edit)
Body: standard OpenAI Chat Completions — `model` (`economy` | `balanced` | `high-thinking`), `messages`
(`system` / `user` / `assistant` with optional `tool_calls` / `tool` with `tool_call_id`), optional `tools`
(`type:"function"`), `tool_choice` (`auto`/`none`), `stream` (bool, default false), `max_tokens`,
`temperature` (clamped to [0, 1]). Extra header `X-Rymiq-Feature`: `chat` | `agent` | `inline_edit` |
`commit_message` | `other` (default `chat`).

Streaming response (`text/event-stream`), OpenAI chunk format:
```
data: {"id":"rq_…","object":"chat.completion.chunk","created":1765000000,"model":"balanced","choices":[{"index":0,"delta":{"role":"assistant","content":"Hel"},"finish_reason":null}]}
data: {"id":"rq_…",…,"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call_1","type":"function","function":{"name":"read_file","arguments":"{\"path\":\"a.py\"}"}}]},"finish_reason":null}]}
data: {"id":"rq_…",…,"choices":[{"index":0,"delta":{},"finish_reason":"stop|tool_calls|length"}],
       "usage":{"prompt_tokens":<n>,"completion_tokens":<n>,"total_tokens":<n>},
       "rymiq":{"route":"<route id>","route_label":"<display name>","credits_used_micros":<n>,"credits_remaining_micros":<n>}}
data: [DONE]
```
Malformed bodies are rejected before anything runs with 400 `invalid_request` (not retried).

Mid-stream failure: `data: {"error":{"code":"upstream_error"|"internal","message":"…"}}` then `data: [DONE]`. When it
arrives before any content the client treats it like the HTTP error with that code (`internal` / `upstream_error`
are transient and retried with backoff).
Non-streaming: standard `chat.completion` object with the same `usage` and `rymiq` fields (failures: 502
`upstream_error` / 500 `internal` in the §4 shape).

Cancelling (closing the HTTP stream, or a WS `cancel`) stops output at once; the request is still billed for what the
provider actually used.

### 3.2 `POST /v1/complete` — autocomplete (fill-in-the-middle)
Request: `{"prefix": "...≤12000 chars", "suffix": "...≤4000 chars", "language": "python", "path": "src/app.py", "max_tokens": 128}`
Response: `{"completion": "text to insert", "route_label": "<display name>"}` (empty string = no suggestion).

### 3.3 `GET /v1/ws` — WebSocket (low-latency autocomplete + streaming chat)
1. Connect (no token in the URL). Within 5 s send `{"type":"auth","token":"<access_token>"}`.
   Server replies `{"type":"ready","session_id":"…","expires_in":<seconds>}` or closes `4401` (`4403` if the session
   was revoked).
2. Requests (each carries a client-chosen `id`, ≤ 64 chars):
   - `{"type":"complete","id":"c1","body":{…same as /v1/complete…}}` → `{"type":"completion","id":"c1","completion":"…","route_label":"…"}`
   - `{"type":"chat","id":"m1","feature":"agent","body":{…same as /v1/chat/completions, stream forced…}}` →
     `{"type":"chunk","id":"m1","data":{…OpenAI chunk…}}` … then `{"type":"done","id":"m1"}`
   - `{"type":"cancel","id":"m1"}` stops a stream/completion (no reply needed).
   - `{"type":"ping"}` → `{"type":"pong"}`.
   - Re-auth before the access token expires: send another `auth` frame **for the same user** → new `ready` (a token
     for a different user closes `4401`).
   - Every `chat` / `complete` frame re-checks the session: an expired token closes `4401` and a revoked device
     closes `4403` at its next request.
   - Frame rate: at most 20 frames / s sustained, bursts up to 40, counting every frame type (more closes `4429`).
     The client paces its frames below that and drops `cancel` frames rather than queueing them when over budget.
3. Errors: `{"type":"error","id":"m1","error":{"code","message"}}` (same codes as §4; unexpected failures use
   `internal`; `session_revoked` / `session_expired` end the session, `invalid_token` / `token_expired` make the
   client refresh and answer the request over HTTPS). Close codes: `4401` auth failed/expired/different user, `4403`
   suspended/revoked (the client calls `GET /me` to tell which: a revoked session answers 401 `session_revoked` and
   ends like it), `4408` auth timeout, `4413` frame too large (> 1 MB), `4429` too many in-flight requests (> 4 per
   connection) or too many frames, `4500` server error. Idle connections (no frame for 120 s) are closed with `1000`.
   A connection closed within 30 s of connecting counts as a failure for the client's reconnect backoff.

## 4. Errors

HTTP errors use `{"error": {"code": "...", "message": "human readable", "upgrade_url": "...optional", ...extra},
"detail": "<same message>"}`. Every 429 from `/api/ide` uses this shape and carries a `Retry-After` header (seconds).

| HTTP | code | client behaviour |
|---|---|---|
| 401 | `invalid_token` / `token_expired` | refresh once, retry once |
| 401 | `session_revoked` / `session_expired` | drop tokens, show "Sign in again" |
| 402 | `quota_exceeded` | show message + upgrade link; suggest `economy` (`"fallback_model":"economy"` when allowed) |
| 403 | `tier_not_in_plan` | the tier is not included in the plan (a tier not included in the plan was requested) |
| 403 | `account_suspended` | show message, link to support |
| 400 | `invalid_request` / `invalid_model` | malformed body / unknown tier: show the message, don't retry |
| 413 | `prompt_too_large` | input above the plan's `max_input_tokens` |
| 429 | `rate_limited` / `too_many_streams` | back off (`Retry-After` header seconds) |
| 429 | `fair_use_limit` | today's fair-use cap reached; carries `resets_at` (ISO 8601) and `Retry-After`, and `fallback_model` (a tier) when another tier can still be used. Show the message + "resets at <local time>", offer "Switch to <tier label>" when `fallback_model` is set, never auto-retry; inline suggestions pause until `resets_at` |
| 503 | `tier_disabled` / `gateway_disabled` / `not_configured` | operator kill switch / missing server config |
| 502 | `upstream_error` | provider failed after server-side fallbacks (transient) |
| 500 | `internal` | unexpected server failure, never billed (transient: retry with backoff) |

Unknown / new codes: the client shows the server's `message` text as sent. A "Switch to <tier>" action is only
offered when the error carries `fallback_model`, using that tier's label from `GET /me`.

## 5. Plans

Plans, prices and limits are published at `https://rymiqai.savatarr.com/#ide` and returned by `GET /me`;
the client never hard-codes them. BYOK (own keys, any provider, local Ollama) is free and unlimited on every
plan, including signed-out.
