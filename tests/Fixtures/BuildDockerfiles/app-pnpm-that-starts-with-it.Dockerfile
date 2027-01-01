FROM node:24.24.0 AS build
ARG SQUID_APP
LABEL squid.app=$SQUID_APP
RUN { echo 1000 > /proc/self/oom_score_adj; } 2>/dev/null; npm install -g --ignore-scripts --no-audit --no-fund --no-update-notifier pnpm@10.34.10
ENV COREPACK_ENABLE_STRICT=0
RUN mkdir /app && chown node:node /app
USER node
WORKDIR /app
COPY --chown=node:node . .
RUN { echo 1000 > /proc/self/oom_score_adj; } 2>/dev/null; pnpm install --frozen-lockfile
ARG SQUID_VERSION
RUN { echo 1000 > /proc/self/oom_score_adj; } 2>/dev/null; pnpm run build
RUN { echo 1000 > /proc/self/oom_score_adj; } 2>/dev/null; rm -f .env .env.local .env.production .env.production.local .npmrc bunfig.toml

FROM node:24.24.0
WORKDIR /app
ENV NODE_ENV=production PORT=3000 HOSTNAME=0.0.0.0 NPM_CONFIG_UPDATE_NOTIFIER=false
COPY --from=build --chown=node:node /app ./
COPY --from=build /usr/local/lib/node_modules/pnpm /usr/local/lib/node_modules/pnpm
RUN ln -s /usr/local/lib/node_modules/pnpm/bin/pnpm.cjs /usr/local/bin/pnpm && mkdir -p /home/node/.config/pnpm && printf '%s\n' manage-package-manager-versions=false package-manager-strict=false > /home/node/.config/pnpm/rc && chown -R node:node /home/node/.config
USER node
EXPOSE 3000
CMD ["npm","run","start"]
