FROM node:24.24.0 AS build
ARG SQUID_APP
LABEL squid.app=$SQUID_APP
ENV COREPACK_HOME=/usr/local/share/corepack COREPACK_ENABLE_DOWNLOAD_PROMPT=0 COREPACK_ENABLE_STRICT=0 YARN_NODE_LINKER=node-modules YARN_ENABLE_TELEMETRY=0
RUN { echo 1000 > /proc/self/oom_score_adj; } 2>/dev/null; corepack enable yarn && corepack prepare yarn@4.12.0 --activate && chown -R node:node /usr/local/share/corepack
RUN mkdir /app && chown node:node /app
USER node
WORKDIR /app
COPY --chown=node:node . .
RUN { echo 1000 > /proc/self/oom_score_adj; } 2>/dev/null; yarn install --immutable
ARG SQUID_VERSION
RUN { echo 1000 > /proc/self/oom_score_adj; } 2>/dev/null; yarn run build
RUN { echo 1000 > /proc/self/oom_score_adj; } 2>/dev/null; rm -f .env .env.local .env.production .env.production.local .npmrc bunfig.toml && rm -rf .yarn/cache .yarn/unplugged

FROM node:24.24.0
WORKDIR /app
ENV NODE_ENV=production PORT=3000 HOSTNAME=0.0.0.0 NPM_CONFIG_UPDATE_NOTIFIER=false
COPY --from=build --chown=node:node /app ./
COPY --from=build --chown=node:node /usr/local/share/corepack /usr/local/share/corepack
RUN corepack enable yarn
ENV COREPACK_HOME=/usr/local/share/corepack COREPACK_ENABLE_DOWNLOAD_PROMPT=0 COREPACK_ENABLE_STRICT=0 YARN_NODE_LINKER=node-modules YARN_ENABLE_TELEMETRY=0 COREPACK_ENABLE_NETWORK=0
USER node
EXPOSE 3000
CMD ["npm","run","start"]
