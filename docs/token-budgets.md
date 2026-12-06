# Token budgets and context optimisation

Branch `feature/token-budget-management`, stacked on `feature/recipe-analysis-ai-platform`.
This is the roadmap's phase-4 prerequisite (see [production-readiness.md](production-readiness.md)):
recipe extraction and tool calling now run inside per-task token budgets.

## Audit: what was there before

| Area | Before this branch |
| --- | --- |
| Chat context | The whole structured context (7 days of meals, today's log, candidates, foods, streak, score), up to 3 knowledge chunks and recent history went with every question. Median input was about **3,840 tokens** (o200k), whatever the question. |
| Output limit | Groq requests sent **no** `max_tokens`. Gemini used `Gemini:MaxOutputTokens` (1,024), with thinking tokens counted inside it. |
| Token counting | None before sending. Provider-reported totals were recorded afterwards. |
| Rate-limit (429) handling | Gemini retried. Groq failed on the first 429. |
| Tool calling | Up to 3 planned calls (`AiToolbox.MaxCalls`), with no token limit on results. The production `AiService` was constructed **without** the toolbox, so saved-recipe tools never ran outside tests. Fixed here. |
| Recipe extraction | One call for any length of text. A long recipe could be cut off at the output limit. |
| Quotas | A token allowance per user (`AI:Usage`, 40,000 tokens per 5 hours) and an ASP.NET rate limit of 10 chat requests per minute. Nothing provider-wide, no spend limit, no concurrency limit. |

Measured provider totals (from `docs/evaluation/results/2026-11-24-llm-gemini-vs-groq.jsonl`,
synthetic questions): Gemini median about 2,050 tokens per answer; Groq `openai/gpt-oss-120b`
median about 2,260 (max 3,088). Reasoning tokens are included in both.

## How a request is budgeted

1. **Effective budget** = min(model context window, `ApplicationRequestLimit`, task `TotalTokens`).
   From that come the output reserve (task output plus the model's reasoning reserve, capped at
   the model's max output), a safety buffer (`SafetyMargin`, at least `MinimumSafetyTokens`) and
   message framing overhead. What remains is available for input.
2. **Counting.** `openai/gpt-oss-*` is counted exactly with the o200k vocabulary
   (Microsoft.ML.Tokenizers). Every other model gets a conservative, script-aware estimate. There
   is no fixed characters-per-token ratio: Latin, Tamil, Sinhala and other characters each have
   their own rate (below).
3. **Routing** (`AiTaskRouter`, rules only, no model call) picks the task, the data it needs and
   the prompt modules. English "how many calories have I eaten / have left today" is answered
   from the database without a model. A question the rules don't recognise (including most Tamil
   and Sinhala) goes to `broad-context`, which sends the same data as before.
4. **Assembly** (`ChatContextAssembler`) removes duplicate knowledge and history, then fills
   knowledge and history up to their sub-budgets. If the request is still too big, it trims in
   this order:
   1. Lower-ranked knowledge sources.
   2. Optional structured fields.
   3. History, which is moved into a short untrusted summary.
   4. The summary itself.
   5. Optional tool results.
   6. The knowledge excerpt. If it is dropped, the answer falls back to insufficient evidence.

   Mandatory content is never trimmed: the system rules, the question, allergies, dietary
   preferences, targets, today's totals and the goal.
5. **If it still doesn't fit**, the next approved, compatible model is tried. The free-tier
   Gemini privacy guard still applies. Otherwise the API returns **422 `context_too_large`**,
   asking the user to narrow the question. Every model call's input and output is recorded in a
   per-request ledger, and rewrites, planning or extra stages stop once
   `AI:TokenBudget:Request` limits would be exceeded.

Citation source IDs are kept in excerpts. Dropping evidence produces the existing
insufficient-evidence response, never an unsupported answer.

## Configuration

All settings are optional; the defaults below apply when unset. Environment-variable form uses
`__`, for example `AI__TokenBudget__Tasks__general-rag__TotalTokens=6000`.

### `AI:TokenBudget`

| Setting | Default | Meaning |
| --- | --- | --- |
| `ApplicationRequestLimit` | 12000 | Ceiling for any one model call. |
| `SafetyMargin` / `MinimumSafetyTokens` | 0.08 / 64 | Headroom kept unused for counting error. |
| `MessageOverheadTokens` / `RequestOverheadTokens` | 8 / 24 | Chat-format framing added to counts. |
| `Estimator:LatinTokensPerChar` | 0.42 | Latin letters, digits, punctuation, JSON, romanised Tamil and Sinhala. |
| `Estimator:TamilTokensPerChar` | 1.0 | Tamil script. |
| `Estimator:SinhalaTokensPerChar` | 1.2 | Sinhala script. |
| `Estimator:OtherTokensPerChar` | 1.5 | Anything else, including emoji. |
| `Tools:MaxCallsPerRequest` / `MaxRounds` | 3 / 1 | Tool calls per question; planning rounds (0 turns planning off). |
| `Tools:MaxResultTokens` / `CallTimeoutSeconds` | 600 / 5 | Per tool result; per tool call. |
| `Request:MaxCumulativeInputTokens` / `MaxCumulativeOutputTokens` | 24000 / 8000 | Across all calls for one user request. |
| `Request:MaxModelCalls` / `MaxDurationSeconds` | 6 / 90 | Calls (including rewrites and extraction stages) and wall time per request. |

Per-task budgets, `Tasks:<task>:{TotalTokens, OutputTokens, HistoryTokens, KnowledgeTokens, MaxKnowledgeChunks}`:

| Task | Total | Output | History | Knowledge | Sources |
| --- | --- | --- | --- | --- | --- |
| simple-nutrition | 4000 | 700 | 300 | 600 | 2 |
| personal-nutrition | 5000 | 800 | 600 | 450 | 1 |
| general-rag | 5500 | 800 | 500 | 1400 | 4 |
| meal-recommendation | 6500 | 900 | 600 | 800 | 2 |
| recipe-extraction | 6000 | 2000 | 0 | 0 | 0 |
| recipe-analysis | 8000 | 900 | 600 | 600 | 1 |
| weekly-summary | 6500 | 1100 | 400 | 450 | 1 |
| tool-calling | 8000 | 500 | 0 | 0 | 0 |
| broad-context | 7000 | 1000 | 600 | 1000 | 3 |

These are **above the specification's proposals** (for example 2,000 for a simple question).
The mandatory rules alone are about 1,100 tokens, and gpt-oss needs a 1,024-token reasoning
reserve inside its output, so 2,000 cannot hold a valid request. The output figures include
the reasoning reserve: 1,024 for gpt-oss, 512 for Gemini 2.5/3, and 512 for unknown models.
They are starting points to be tuned from the admin dashboard, not measured requirements.

### `AI:Quotas`

| Setting | Default | Meaning |
| --- | --- | --- |
| `RequestsPerUserPerMinute` | 6 | 429 `rate_limited`. Counts in-flight requests, so parallel requests can't slip past. |
| `TokensPerUserPerDay` | 0 (off) | 429 `daily_limit`. The existing `AI:Usage` allowance still applies (429 `allowance_used`). |
| `MaxConcurrentRequests` / `QueueWaitSeconds` | 16 / 2 | Process-wide slots; 503 `ai_busy` after the wait. |
| `ReservationTokens` | 3000 | Tokens held against a user's allowance while a request is in flight. |
| `DailySpendLimitUsd` / `MonthlySpendLimitUsd` | 0 (off) | 503 `spend_limit`, estimated from `AI:Pricing`. |
| `Providers:<name>:TokensPerDay` / `RequestsPerMinute` | unset | Provider-wide caps. When reached, the approved fallback is used if the privacy guard allows it; otherwise 503 `provider_quota`. |

`AI:Pricing:<Provider>:InputPerMillion` and `OutputPerMillion` (USD) are used for cost
estimates and spend limits. They are not provider billing, and are unset by default, so the
estimated cost reads 0 until they are set.

### Groq

`Groq:MaxAttempts` (2) and `Groq:MaxRetryDelaySeconds` (8): a 429 is retried after
`Retry-After` or a backoff. If the provider asks for a longer wait, the request fails at once
rather than holding the user.

All refusals carry a `message` and `code`. 429 responses and `ai_busy` set `Retry-After`.

## Admin dashboard

Admin portal → **AI usage** now has a *Token budgets* section, backed by
`GET /api/admin/ai/token-usage`. It shows, by task:

- Provider-reported input, output and reasoning tokens (measured).
- NutriPath's pre-send count and its per-part split: rules, question, user data, knowledge,
  history and tools. This is labelled "counted": exact for o200k, estimated otherwise.
- The configured budget, overflow events, and what was trimmed.

Count accuracy (provider input ÷ NutriPath count) is reported per counting method, so the
estimator rates can be tuned from real traffic. Requests refused for budget or quota are
listed separately. No prompts, answers or health data are shown. `GET /api/admin/ai/capabilities`
now lists each model's tokenizer, reasoning reserve, budgets, pricing, quotas and latest language
evaluation.

## Migration

`20261206005910_AddTokenBudgetMetrics` adds nullable token-breakdown columns to
`AiRequestMetrics`, plus `ModelCalls` (0 on existing rows, meaning unknown) and `BudgetOverflow`
(false). It is additive. Roll back with:

```bash
dotnet ef database update 20261205173300_AddAiTaskToRequestMetrics --project backend/NutriPath.Api --connection "<connection string>"
```

Rolling back drops only the new metric columns. Checked on a throwaway local PostgreSQL 18:

- Upgraded a database holding existing metric rows.
- Rolled back, then upgraded again; the rows were kept.
- Applied all migrations to a fresh database.
- `has-pending-model-changes` reports none.

It has not been run on the production PostgreSQL 16.

## Measured results (2026-12-06, synthetic data, no model calls)

### Tokens per character with o200k

Over the repo's evaluation questions and app strings:

| Text | Typical | Worst single string |
| --- | --- | --- |
| English | 0.21 | 0.31 |
| Tamil / Sinhala typed in English letters | 0.32–0.34 | 0.40 |
| Tamil script | 0.35–0.38 | 0.60 |
| Sinhala script | 0.55–0.57 | 0.77 |

The estimator's rates sit above every worst case. A test checks that across 392 texts it never
counts fewer tokens than o200k. At 0.34 for Latin it undercounted 11 romanised questions,
hence 0.42.

### Before and after

Input tokens per chat request, for 131 questions (27 English, 52 Tamil and 52 Sinhala, native
and transliterated) from `docs/evaluation/multilingual-questions.json`. The synthetic user has a
peanut allergy, is vegetarian, and has 7 days of meals and 12 history turns. Full per-question
results are in [evaluation/results/2026-12-06-token-budget-comparison.json](evaluation/results/2026-12-06-token-budget-comparison.json),
reproduced by `TokenBudgetMeasurementTests` with `NUTRIPATH_TOKEN_REPORT` set.

| | Before (o200k) | After (o200k) |
| --- | --- | --- |
| Total over 131 questions | 501,126 | 425,534 (**−15.1%**) |
| English median | 3,824 | 2,348 (−39%) |
| Tamil median | 3,840 | 3,750 (−2%) |
| Sinhala median | 3,844 | 3,756 (−2%) |

| Task (questions) | Median before | Median after | Budget |
| --- | --- | --- | --- |
| simple-nutrition (3) | 3,807 | 1,779 | 4,000 |
| personal-nutrition (16) | 3,826 | 2,352 | 5,000 |
| general-rag (21) | 3,833 | 2,080 | 5,500 |
| meal-recommendation (1) | 3,896 | 2,599 | 6,500 |
| broad-context (90) | 3,842 | 3,756 | 7,000 |

No question needed trimming to fit, and every request kept allergies, dietary preferences and
targets (asserted by the test). These figures cover **prompt size only**: answer quality,
citation validity and latency after the change were not measured, because no live model was
called.

## Tests

`TokenBudgetTests.cs` (55 tests) and `TokenBudgetMeasurementTests.cs` (1) cover:

- Counting in each script, including mixed and romanised text.
- Budget planning per model, and reasoning reserves.
- Groq `max_completion_tokens`, truncation and 429 retries.
- Knowledge and history deduplication and selection, the trimming order, mandatory content and
  the untrusted summary.
- Routing and direct answers.
- 422 `context_too_large` end to end, and the compatible-model fallback with the privacy guard.
- Ledger limits on rewrites; tool-call deduplication, caps and result shortening.
- Quotas: rate, concurrency, reservations and provider caps.
- Truncated structured output.
- Staged recipe extraction: splitting, merging, no lost ingredients and no invented quantities.

| Suite | Result (local, 2026-12-06) |
| --- | --- |
| Backend | 543 passed, 2 skipped (skips existed before) |
| Admin portal | 22 passed; `tsc -b` clean |

The mobile app was not changed: it already shows the server's `message` for any error.

## Limitations

- **No live model calls.** Accuracy, latency and citation validity after the change are
  unmeasured. Run the admin model evaluation after deploying, and compare the count-accuracy
  card against real traffic.
- **Tokenizers.** Only o200k is exact. Gemini's `countTokens` endpoint isn't used (it would cost a
  network call per request), and Llama and Gemini vocabularies were not measured. Their
  estimates are conservative by design, so they may waste some budget.
- **Tamil and Sinhala routing.** There is no reviewed lexicon, so most of those questions get
  broad context and save only about 2%. Direct answers are English only. Refusal messages are
  English only.
- **Single instance.** Concurrency slots, in-flight reservations and per-minute counting are
  in-process. Several API instances each enforce them separately; a shared store (for example
  Redis) is needed before scaling out. Provider-wide counts read the metrics table, so they are
  shared but lag by the requests in flight.
- **History summary.** It is deterministic (earlier questions only, no answers), not a model
  summary. It is labelled untrusted in the prompt.
- **Cost figures** are estimates from configured prices, not provider invoices.
- **Budgets** are initial values from prompt-size measurements, not from answer-quality testing.
