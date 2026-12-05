# Recipe analysis, model-agnostic AI and production hardening

Branch `feature/recipe-analysis-ai-platform`. This page covers what the branch adds, how to
configure it, how to apply and reverse its migrations, and what is not yet verified.

## What changed

| Area | Summary | Main code |
| --- | --- | --- |
| Nutrient provenance | Each food keeps its source, a data status (legacy, source-reported, user-entered, estimated or verified) and a measurement basis (per 100 g or per 100 mL). From now on a missing nutrient is stored as unknown, never as 0. Existing zeros are not rewritten; they are marked legacy and shown with a caution. Logged items list unknown core nutrients in `MealItems.UnknownNutrients`, and day totals report them as "at least". | `Models/NutrientProvenance.cs`, `Services/Nutrition/NutrientCatalog.cs`, `MealSnapshot` in `Services/MealService.cs` |
| Unit conversion | `MeasurementConversion` converts mass-to-mass and volume-to-volume directly. It converts between mass and volume only with a known density or portion weight. 1 mL is never treated as 1 g. | `Services/Nutrition/MeasurementConversion.cs` |
| Account security | OTP codes are stored hashed in a challenge table with attempt limits. Each device has its own session, and a replayed refresh token revokes that session. Users can list and revoke sessions. | `Controllers/SessionsController.cs`, `Services/AuthService.cs` |
| Recipes | Saved recipes are owned by one user and versioned. The backend calculates nutrition per serving, per 100 g and in total; a total that is missing data is shown as a lower bound. Logging a recipe snapshots the recipe version. | `Services/RecipeService.cs`, `Services/Nutrition/RecipeCalculator.cs`, `Controllers/RecipesController.cs` |
| Mobile recipe UI | An "Add entry" hub lists 8 ways to add food, plus recent items. Users can build a recipe with a live preview, view per-serving / per-100 g / total figures, calculate a portion and log it. | `screens/AddEntryScreen.tsx`, `RecipeEditorScreen.tsx`, `RecipeDetailScreen.tsx` |
| Model-agnostic prompts | Shared prompt components feed versioned templates; each template has a SHA-256 fingerprint. A capability registry records how each model handles structured output (schema, JSON mode or prompt only). Structured output is validated against a schema and business rules, with one corrective rewrite. | `Services/Llm/PromptLibrary*.cs`, `ModelCapabilities.cs`, `StructuredGeneration.cs` |
| AI recipe extraction | Turns free text (English, Sinhala, Tamil) into a draft recipe. The draft asks clarification questions where needed and is never saved without the user's review. The model returns names and quantities only; every nutrient value comes from the catalogue. | `Services/RecipeExtractionService.cs`, `screens/RecipeFromTextScreen.tsx` |
| Read-only AI tools | The assistant can look up the user's own saved recipes and their backend-calculated nutrition. Tools are read-only, scoped to the user, schema-checked and time-limited. | `Services/Llm/AiToolbox.cs` |
| Nutrition labels | A deterministic parser reads pasted label text (per 100 g/mL or per serving, kJ to kcal, salt to sodium). Photos are read only when an OCR provider is configured. Either way, the result pre-fills a form the user checks before saving. | `Services/Ocr/*`, `Controllers/NutritionLabelsController.cs`, `screens/LabelScanScreen.tsx` |
| Weekly score | Rules `weekly-2026.12-v2`. Partly unknown nutrients are flagged as low-confidence. When fewer than half of logged items have a value, that nutrient is excluded and the remaining weights are renormalised. The score adds quality, consistency, completeness, a rules version and notes. Complete data scores exactly as before. | `Services/WeeklyScoreService.cs` |
| Allergy safety | AI meal suggestions now use the same allergen synonym groups as packaged-food checks (for example, dairy also matches whey and ghee). The check covers the food name, allergen tags and ingredient list. | `AllergenMatcher` in `Services/PackagedFoodImporter.cs` |
| Model evaluation | Admins can run a fixed synthetic suite against any model and get deterministic checks. To activate a model that isn't in the capability registry, it must pass the suite for the current prompt, or an admin must apply an audited override. | `Services/Llm/ModelEvaluation.cs`, `features/ai/ModelEvaluationCard.tsx` |
| Reliability | A per-provider circuit breaker: after 3 consecutive failures, the provider is skipped for 60 s whenever a permitted fallback exists. | `Services/Llm/ProviderCircuitBreaker.cs` |

Embeddings are separate from the chat model. Changing the chat model does not affect semantic
search.

## New endpoints

Mobile API (authenticated user):

- Recipes:
  - `GET/POST /api/recipes`
  - `GET/PUT/DELETE /api/recipes/{id}`
  - `POST /api/recipes/{id}/duplicate`
  - `GET /api/recipes/{id}/versions`
  - `GET /api/recipes/{id}/portion`
  - `POST /api/recipes/{id}/log`
- Recipe analysis:
  - `POST /api/recipes/analyze` (preview, nothing saved)
  - `POST /api/recipes/extract` (AI draft; needs both the `assistant.enabled` and `ai.recipeAnalysis` flags)
- Nutrition labels: `GET /api/foods/label/status`, `POST /api/foods/label/parse`, `POST /api/foods/label/scan`
- Recent items: `GET /api/meals/recent`
- Device sessions: `GET /api/account/sessions`, `DELETE /api/account/sessions/{id}`, `POST /api/account/sessions/revoke-others`

Existing responses only gained optional fields. For example, `WeeklyScoreResponse` adds
`quality`, `consistency`, `completeness`, `rulesVersion` and `notes`, and each component adds
`lowConfidence`, `excluded` and `coverage`.

Admin API:

- `GET /api/admin/ai/prompts`: templates, versions and fingerprints.
- `GET /api/admin/ai/capabilities`: what each configured model is relied on for.
- `GET/POST /api/admin/ai/model-evaluations`: needs `ai.evaluate`. This evaluates model output; the retrieval benchmarks at `/api/admin/evaluations` don't call a model.
- `PUT /api/admin/ai/configuration` returns `409` with `code: "model_not_evaluated"` for an unknown, unevaluated model. Send `acceptUnevaluatedModel: true` to override. The override needs `ai.providers.manage` and is written to the history note and the audit log.
- `GET /api/admin/ai/reliability`: circuit-breaker state.

## Configuration

| Setting | Default | Notes |
| --- | --- | --- |
| Feature flag `ai.recipeAnalysis` | on | Turns AI recipe extraction off without a deploy (admin portal → Settings). |
| AI configuration `toolPlanningEnabled` | off | Lets the model choose read-only lookups. This costs one extra model call per question. Recipes named in a question are looked up without it. |
| `Ocr__Provider` | `none` | Set to `google-vision` to enable photo scanning. Pasted label text always works. |
| `Ocr__GoogleVision__ApiKey` | (unset) | Put it in secret configuration only. It is sent to Google in a header and never reaches the mobile app. |

Privacy: label photos go only to the OCR provider an administrator configured. They are not
stored, and only the text comes back. Recipe text is not stored by the extraction endpoint;
only token counts and operational metrics are kept. Model evaluations send fixed synthetic text,
never user data. The free-tier Gemini guard still applies to failover and to the circuit
breaker: real users are never routed to free-tier Gemini.

## Migrations

This branch adds four migrations on top of `20261124235521_AddAdminOperations`:

| Migration | Effect on existing data |
| --- | --- |
| `20261205164328_AddNutrientProvenance` | Adds provenance and basis columns, and a food-portions table. Makes fibre, sugar and sodium nullable, and `MealItems.FoodId` nullable (recipe items). Existing values are kept. |
| `20261205170006_AddDeviceSessionsAndOtpChallenges` | Adds session and OTP-challenge tables, and **clears pending plaintext verification and reset codes**. Anyone partway through verifying or resetting must request a new code. |
| `20261205171148_AddRecipes` | Adds recipe, version and ingredient tables, and `MealItems.RecipeId`. |
| `20261205173300_AddAiTaskToRequestMetrics` | Adds `AiRequestMetrics.Task`, set to `chat` on existing rows. |

### Applying

The `migrate` service applies them automatically on `docker compose ... up -d --build` (see
[deployment.md](deployment.md)). Take a backup first:

```bash
docker compose -f infrastructure/docker/docker-compose.prod.yml --env-file infrastructure/docker/.env.production \
  exec -T db pg_dump -Fc -U nutripath nutripath > before-recipes.dump
```

Without Docker:

```bash
dotnet ef database update --project backend/NutriPath.Api --connection "<connection string>"
```

### Rolling back

The previous release **cannot** run against the new schema, because nutrient columns that can
now be null would fail to load. Roll back the schema before (or together with) the code:

```bash
dotnet ef database update 20261124235521_AddAdminOperations --project backend/NutriPath.Api --connection "<connection string>"
```

Rolling back loses data:

- Recipes and their versions are deleted.
- Meal items logged from a recipe are deleted.
- Unknown fibre, sugar and sodium values become 0 again.
- Device sessions and OTP challenges are dropped, so users sign in again.

To keep that data, restore the backup instead.

### How the migrations were checked

On PostgreSQL 18 (a throwaway local cluster, not production):

- A fresh database applied all 19 migrations.
- A database at `AddAdminOperations` with existing users, foods, meal items and AI metrics was upgraded, rolled back to `AddAdminOperations` and upgraded again. Row counts were kept, and existing metrics were backfilled with `chat`.
- `dotnet ef migrations has-pending-model-changes` reports no changes.

The production stack runs PostgreSQL 16 with pgvector. These migrations have not been run there.

## Test results (local, 2026-12-05)

| Suite | Result |
| --- | --- |
| Backend (`dotnet test tests/NutriPath.Api.Tests`) | 487 passed, 2 skipped (the skips existed before this branch) |
| Mobile (`npx jest`) | 129 passed; `tsc --noEmit` clean; `expo lint` has 0 errors and 22 warnings. The warnings were there before this branch, except one in an uncommitted local file outside this branch. |
| Admin portal (`vitest`, `tsc -b`) | 21 passed; typecheck clean |

All AI tests use scripted model replies. No live model was called.

## Not yet verified

- **Live model behaviour.** No evaluation has been run against real Gemini or Groq models, so there are no accuracy figures. Run the model evaluation in the admin portal after deploying, before relying on extraction.
- **Google Vision OCR.** Covered only by a fake provider; it has not been called with a real key. The parser is tested on synthetic labels only, not on photos of real packaging.
- **Sinhala and Tamil extraction quality.** The prompts and checks support these languages, but no native speaker has reviewed the outputs.
- **Clinical review.** The weekly score limits (sugar 50 g, sodium 2300 mg) and defaults are general adult guidance. The app says so, and makes no clinical claim. A dietitian has not reviewed them.
- **Allergen matching.** This is best-effort keyword matching, not a guarantee. Missing allergen information is reported as unknown, not as safe.
- **Multiple instances.** The circuit breaker and the one-request-per-user gate keep their state in memory, per API instance.
