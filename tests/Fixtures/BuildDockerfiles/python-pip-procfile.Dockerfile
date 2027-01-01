FROM python:3.12.16 AS build
ARG SQUID_APP
LABEL squid.app=$SQUID_APP
RUN useradd --create-home --uid 1000 --shell /bin/bash app && mkdir /app && chown app:app /app
USER app
WORKDIR /app
ENV PATH=/app/.venv/bin:$PATH VIRTUAL_ENV=/app/.venv UV_PYTHON=/usr/local/bin/python UV_PYTHON_DOWNLOADS=never UV_NO_CACHE=1 POETRY_VIRTUALENVS_IN_PROJECT=true POETRY_NO_INTERACTION=1
COPY --chown=app:app . .
RUN { echo 1000 > /proc/self/oom_score_adj; } 2>/dev/null; /usr/local/bin/python -m venv .venv && .venv/bin/pip install --no-cache-dir --disable-pip-version-check --root-user-action=ignore -r requirements.txt

FROM python:3.12.16
RUN useradd --create-home --uid 1000 --shell /bin/bash app
WORKDIR /app
ENV PATH=/app/.venv/bin:$PATH VIRTUAL_ENV=/app/.venv PYTHONUNBUFFERED=1 PORT=3000
COPY --from=build --chown=app:app /app ./
USER app
EXPOSE 3000
CMD ["/bin/bash","-c","web=\"$(tr -d '\\r' < Procfile | sed -n 's/^[[:space:]]*web[[:space:]]*:[[:space:]]*//p' | head -n 1)\"\n[ -n \"$web\" ] || { echo \"The Procfile has no line 'web: ...', so nothing says how the app starts.\" >&2; exit 1; }\nexec /bin/bash -c \"$web\""]
