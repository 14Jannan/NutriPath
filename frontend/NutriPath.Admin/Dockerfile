# Builds the admin portal and serves it with Caddy, which also terminates HTTPS and proxies /api
# to the API, so the portal and API share one origin (the admin refresh cookie is SameSite=Strict).
FROM node:22-alpine AS build
WORKDIR /app
COPY package.json package-lock.json ./
RUN npm ci
COPY . .
RUN npx vite build

FROM caddy:2-alpine
COPY --from=build /app/dist /srv/admin
COPY Caddyfile /etc/caddy/Caddyfile
