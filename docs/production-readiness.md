# Production readiness implementation plan

Baseline: main at 967e07d. Develop each phase on a feature branch and use the existing GitHub Actions checks before merging.

| Phase | Existing implementation to retain | Changes and affected paths |
| --- | --- | --- |
| 1 Food data | USDA sync and lookup cache, Sri Lankan seeds, private foods | Add packaged product provider, barcode and OCR review. Extend FoodsController, Food, MealItem and their DTOs with nullable nutrient coverage and provenance. Add additive migrations and update mobile AddFood, FoodSearch and FoodDetail. |
| 2 Recipes | MealService already snapshots nutrients | Add owner-scoped recipe and ingredient tables, recipe endpoints and mobile editor. Convert quantities using explicit portions or density. Carry frozen source and quantity into meal snapshots. |
| 3 Targets and scoring | NutritionCalculationService, WeeklyScoreService and ScoringRules | Version scoring contracts, add day completion storage and endpoints, and update summaries and dashboard. Verify dietary guidance before changing targets. |
| 4 AI | AI provider selector, hybrid retrieval, deterministic facts, encrypted history | Extend AiContextBuilder, GroundedNutritionAnswer and provider adapters with typed validation, attribution, evaluation and read-only tools. Update AI screen and dietary safety tests. |
| 4a Token budgets (before advanced extraction and tools) | Provider selector, usage allowance, rate limits, request metrics | Per-task token budgets, exact o200k counting with conservative estimates elsewhere, rule-based routing, budgeted context assembly, staged recipe extraction, tool and request limits, quotas and admin monitoring. See [token-budgets.md](token-budgets.md). |
| 5 Security and privacy | AuthService, rate limits, encrypted history, admin data requests | Audit ownership and session flows, strengthen OTP storage and lifecycle where needed, add user-facing consent and retention controls. Validate with concurrent refresh and endpoint tests. |
| 6 Reliability | USDA cache, admin BackgroundJobs, Docker Compose | Measure PostgreSQL queries first. Extend provider resilience and durable jobs. Measure shared rate limiting needs before selecting Redis. |
| 7 Mobile UX | Existing food logging, detail, dashboard and chat screens | Integrate new food workflows, source and completeness UI, localization and accessible summary states. |
| 8 Admin | Food management, audit, jobs, knowledge and evaluation services | Extend existing admin contracts and screens for corrections, credentialed reviews and aggregate quality metrics. |
| 9 Verification | Backend tests, mobile tests and multilingual evaluation fixtures | Add mocked provider tests, PostgreSQL migration and snapshot checks, device flows, versioned evaluation cases and measured performance tests. |
| 10 Release | README, Docker and GitHub Actions | Update architecture, schema, API and deployment docs. Run CI and publish measured results and screenshots with PR links. |

Legacy nutrient zeros require a distinct unknown provenance state unless confirmed by a source. Validate migrations against both fresh PostgreSQL and an upgraded database with historical meal records before deployment.

## Packaged product preview

Authenticated clients can call GET /api/foods/barcode/{barcode} with a GTIN-8, UPC-A, EAN-13 or GTIN-14. The endpoint returns an attributed product preview, 400 for invalid input, 404 for an unknown product, 429 when the local lookup budget is exhausted, or 503 on upstream failure. Nutrient fields retain explicit zeros and return null for unreported values. Energy keys indicate kcal or kJ. Other listed nutrients use Open Food Facts mass values in grams per normalized reference amount.

The provider uses the requested Open Food Facts v2 endpoint and requires no credentials. Open Food Facts currently recommends v3 for new integrations. Product hits are cached for 12 hours and misses for five minutes. The process-local rate budget is designed for a single API instance. Coordinate the budget across instances sharing an egress IP before enabling a multi-instance rollout.

Open Food Facts product data is community-provided. Use the returned source link for attribution. Review the ODbL database terms and CC BY-SA image terms before persisting, combining, or redistributing provider data. The preview cache is separate from the USDA and private food tables. The current preview contract does not create a meal item or a shared catalog row.

- [Open Food Facts API documentation](https://openfoodfacts.github.io/openfoodfacts-server/api/)
- [Open Food Facts reuse terms](https://world.openfoodfacts.org/terms-of-use)
