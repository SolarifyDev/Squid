FROM node:24.24.0 AS build
ARG SQUID_APP
LABEL squid.app=$SQUID_APP
COPY --from=oven/bun:1.5.0 /usr/local/bin/bun /usr/local/bin/bun
RUN mkdir /app && chown node:node /app
USER node
WORKDIR /app
COPY --chown=node:node . .
RUN { echo 1000 > /proc/self/oom_score_adj; } 2>/dev/null; bun install
RUN { echo 1000 > /proc/self/oom_score_adj; } 2>/dev/null; bun run build
RUN for d in dist build out .output public; do f=$(find "$d" -name index.html -not -path '*/node_modules/*' 2>/dev/null | awk -F/ '{ print NF, $0 }' | sort -n | head -n 1 | cut -d' ' -f2-); if [ -n "$f" ]; then cp -r "$(dirname "$f")" /tmp/site; exit 0; fi; done; echo 'The build made no index.html, so there is no site to show.'; exit 1
RUN printf '%s\n' '{' ' admin off' ' auto_https off' ' persist_config off' '}' ':3000 {' ' root * /srv' ' encode gzip' ' @own404 file /404.html' ' handle @own404 {' '  try_files {path} {path}/index.html =404' '  file_server' ' }' ' handle {' '  try_files {path} {path}/index.html /index.html' '  file_server' ' }' ' handle_errors 404 {' '  rewrite * /404.html' '  file_server' ' }' '}' > /tmp/Caddyfile

FROM caddy:2.11.9
COPY --from=build /tmp/Caddyfile /etc/caddy/Caddyfile
COPY --from=build /tmp/site /srv
USER 1000:1000
EXPOSE 3000
CMD ["caddy","run","--config","/etc/caddy/Caddyfile"]
