FROM node:24.24.0 AS build
ARG SQUID_APP
LABEL squid.app=$SQUID_APP
COPY --from=oven/bun:1.5.0 /usr/local/bin/bun /usr/local/bin/bun
RUN mkdir /app && chown node:node /app
USER node
WORKDIR /app
COPY --chown=node:node . .
RUN { echo 1000 > /proc/self/oom_score_adj; } 2>/dev/null; bun install --frozen-lockfile
ARG SQUID_VERSION
RUN { echo 1000 > /proc/self/oom_score_adj; } 2>/dev/null; bun run build
RUN { echo 1000 > /proc/self/oom_score_adj; } 2>/dev/null; rm -f .env .env.local .env.production .env.production.local .npmrc bunfig.toml

FROM node:24.24.0
WORKDIR /app
ENV NODE_ENV=production PORT=3000 HOSTNAME=0.0.0.0 NPM_CONFIG_UPDATE_NOTIFIER=false
COPY --from=build --chown=node:node /app ./
USER node
EXPOSE 3000
CMD ["sh","-c","node server.js & p=$!; trap 'kill $p' TERM INT; wait $p; s=$?; wait $p 2>/dev/null; exit $s"]
