FROM python:3.12.16 AS build
ARG SQUID_APP
LABEL squid.app=$SQUID_APP
RUN { echo 1000 > /proc/self/oom_score_adj; } 2>/dev/null; python -m venv /opt/poetry && /opt/poetry/bin/pip install --no-cache-dir --disable-pip-version-check --root-user-action=ignore poetry==2.5.4 && ln -s /opt/poetry/bin/poetry /usr/local/bin/poetry
RUN useradd --create-home --uid 1000 --shell /bin/bash app && mkdir /app && chown app:app /app
USER app
WORKDIR /app
ENV PATH=/app/.venv/bin:$PATH VIRTUAL_ENV=/app/.venv UV_PYTHON=/usr/local/bin/python UV_PYTHON_DOWNLOADS=never UV_NO_CACHE=1 POETRY_VIRTUALENVS_IN_PROJECT=true POETRY_NO_INTERACTION=1
COPY --chown=app:app . .
RUN { echo 1000 > /proc/self/oom_score_adj; } 2>/dev/null; /usr/local/bin/python -m venv .venv && poetry install --only main --no-root
RUN { echo 1000 > /proc/self/oom_score_adj; } 2>/dev/null; python -c 'import gunicorn' 2>/dev/null || .venv/bin/pip install --no-cache-dir --disable-pip-version-check --root-user-action=ignore gunicorn==27.0.1

FROM python:3.12.16
RUN useradd --create-home --uid 1000 --shell /bin/bash app
WORKDIR /app
ENV PATH=/app/.venv/bin:$PATH VIRTUAL_ENV=/app/.venv PYTHONUNBUFFERED=1 PORT=3000
COPY --from=build --chown=app:app /app ./
USER app
EXPOSE 3000
CMD ["/bin/bash","-c","exec gunicorn --bind \"0.0.0.0:$PORT\" --threads 8 --chdir src app:server"]
