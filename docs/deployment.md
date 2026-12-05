# Deploying NutriPath

The production stack runs on one server with Docker. It is defined in
`infrastructure/docker/docker-compose.prod.yml`:

```mermaid
flowchart LR
  Phone[Mobile app] -- HTTPS /api --> Web
  Browser[Admin portal] -- HTTPS --> Web
  Web[web: Caddy<br/>HTTPS, portal, /api proxy] --> API[api: ASP.NET Core]
  API --> DB[(db: PostgreSQL 16 + pgvector)]
  API --> Emb[embeddings: e5-small worker]
  Migrate[migrate: EF bundle, runs once] --> DB
  Backup[backup: nightly pg_dump] --> DB
```

| Service | What it does |
| --- | --- |
| `web` | Caddy. Gets and renews the HTTPS certificate for `NUTRIPATH_DOMAIN`, serves the admin portal, and forwards `/api` to the API. Portal and API share one origin, which the admin sign-in cookie needs. |
| `api` | The NutriPath API (`backend/NutriPath.Api/Dockerfile`). |
| `migrate` | Applies database migrations, then exits. The API starts only after it succeeds. |
| `db` | PostgreSQL 16 with pgvector, data in the `db-data` volume. |
| `embeddings` | The multilingual embedding worker used for semantic search. It downloads the model (about 500 MB) on first start. |
| `backup` | A compressed `pg_dump` every 24 hours into the `backups` volume, keeping `BACKUP_KEEP_DAYS` days. |

## What you need

- A server with Docker (2 vCPU, 4 GB RAM is enough to start), ports 80 and 443 open.
- A domain name with an `A` record pointing at the server, e.g. `admin.nutripath.example`.
- Values for `infrastructure/docker/.env.production` (see the example file): a database password,
  three 32-byte keys (`openssl rand -base64 32`), SMTP details for an email service, and the
  Groq, Gemini and USDA API keys (these can also be added later in the admin portal).

## First deployment

```bash
git clone https://github.com/14Jannan/NutriPath.git && cd NutriPath
cp infrastructure/docker/.env.production.example infrastructure/docker/.env.production
# edit infrastructure/docker/.env.production
docker compose -f infrastructure/docker/docker-compose.prod.yml --env-file infrastructure/docker/.env.production up -d --build

# Create the first SuperAdmin (prompts for email and password), then sign in at https://<domain>
docker compose -f infrastructure/docker/docker-compose.prod.yml --env-file infrastructure/docker/.env.production \
  exec api dotnet NutriPath.Api.dll admin bootstrap

# Load the reviewed nutrition knowledge, then turn on semantic search
docker compose -f infrastructure/docker/docker-compose.prod.yml --env-file infrastructure/docker/.env.production \
  exec api dotnet NutriPath.Api.dll knowledge seed
docker compose -f infrastructure/docker/docker-compose.prod.yml --env-file infrastructure/docker/.env.production \
  exec api dotnet NutriPath.Api.dll knowledge enable-vector
```

Then in the admin portal: **Embeddings → Re-index all**. Set `EXPO_PUBLIC_API_BASE_URL` and
`EXPO_PUBLIC_ADMIN_PORTAL_URL` in `frontend/NutriPath.Mobile/eas.json` to `https://<domain>` before
building the app.

## Updating

```bash
git pull
docker compose -f infrastructure/docker/docker-compose.prod.yml --env-file infrastructure/docker/.env.production up -d --build
```

`migrate` runs again automatically and applies only new migrations. Take a backup before
updating. Migrations up to `AddAdminOperations` are additive, so the previous image can run
against them. The recipe and nutrient-provenance release is not: to roll its code back, roll back
the schema first or restore the backup. See
[recipe-analysis-ai-platform.md](recipe-analysis-ai-platform.md#migrations).

## Backups and restores

Backups stay on the same disk until you copy them off. Copy them somewhere else at least weekly:

```bash
docker run --rm -v nutripath_backups:/backups -v "$PWD":/out alpine sh -c 'cp /backups/*.dump /out/'
```

Restore into the running database (this replaces its contents):

```bash
docker compose -f infrastructure/docker/docker-compose.prod.yml --env-file infrastructure/docker/.env.production stop api
docker compose -f infrastructure/docker/docker-compose.prod.yml --env-file infrastructure/docker/.env.production \
  exec -T db pg_restore --clean --if-exists --no-owner -U nutripath -d nutripath < nutripath-YYYYMMDDTHHMMSSZ.dump
docker compose -f infrastructure/docker/docker-compose.prod.yml --env-file infrastructure/docker/.env.production start api
```

Practise a restore before you need one.

## Security notes

- `.env.production` holds every secret. It is git-ignored; keep it readable only by the deploy user.
- The API trusts `X-Forwarded-For` only from the `web` container's network (`Https__KnownNetworks`),
  so per-user rate limits work behind the proxy and clients can't spoof their address.
- Caddy sets HSTS, a strict Content-Security-Policy and frame blocking for the portal.
- Label photo scanning is off until `Ocr__Provider=google-vision` and `Ocr__GoogleVision__ApiKey`
  are set; pasting label text works without it.
- Free-tier Gemini is kept away from real users (`Gemini__FreeTier=true`,
  `Gemini__RealUserDataApproved=false`); change this only after a privacy review.

## Mobile app builds

`frontend/NutriPath.Mobile/eas.json` has three profiles: `development` (your LAN API),
`preview` (an installable Android APK for testers) and `production` (store builds).
The app identifiers are `com.nutripath.mobile` on iOS and Android; change them before the
first store upload if you want different ones, because they can't be changed afterwards.

```bash
cd frontend/NutriPath.Mobile
npx eas-cli@latest login
npx eas-cli@latest build --profile preview --platform android
npx eas-cli@latest build --profile production --platform all
```

Store publishing needs an Apple Developer account and a Google Play developer account.
