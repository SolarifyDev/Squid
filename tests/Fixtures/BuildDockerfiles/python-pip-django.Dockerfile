FROM python:3.12.16 AS build
ARG SQUID_APP
LABEL squid.app=$SQUID_APP
RUN useradd --create-home --uid 1000 --shell /bin/bash app && mkdir /app && chown app:app /app
USER app
WORKDIR /app
ENV PATH=/app/.venv/bin:$PATH VIRTUAL_ENV=/app/.venv UV_PYTHON=/usr/local/bin/python UV_PYTHON_DOWNLOADS=never UV_NO_CACHE=1 POETRY_VIRTUALENVS_IN_PROJECT=true POETRY_NO_INTERACTION=1
COPY --chown=app:app . .
RUN { echo 1000 > /proc/self/oom_score_adj; } 2>/dev/null; /usr/local/bin/python -m venv .venv && .venv/bin/pip install --no-cache-dir --disable-pip-version-check --root-user-action=ignore -r requirements.txt
RUN { echo 1000 > /proc/self/oom_score_adj; } 2>/dev/null; python -c 'import gunicorn' 2>/dev/null || .venv/bin/pip install --no-cache-dir --disable-pip-version-check --root-user-action=ignore gunicorn==27.0.1

FROM python:3.12.16
RUN useradd --create-home --uid 1000 --shell /bin/bash app
WORKDIR /app
ENV PATH=/app/.venv/bin:$PATH VIRTUAL_ENV=/app/.venv PYTHONUNBUFFERED=1 PORT=3000
COPY --from=build --chown=app:app /app ./
USER app
EXPOSE 3000
CMD ["/bin/bash","-c","set -- */wsgi.py\n[ \"$#\" = 1 ] && [ -f \"$1\" ] || { echo \"Django's wsgi.py was not found in exactly one folder of the project.\" >&2; exit 1; }\nif grep -rqsE '^[[:space:]]*STATIC_ROOT[[:space:]]*=' --include='*.py' --exclude-dir=.venv .; then\n  python manage.py collectstatic --noinput || { echo \"'manage.py collectstatic' failed, so the app was not started. The lines above say why.\" >&2; exit 1; }\nfi\nexec gunicorn --bind \"0.0.0.0:$PORT\" --threads 8 \"${1%/wsgi.py}.wsgi\""]
