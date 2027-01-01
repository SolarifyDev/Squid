FROM mcr.microsoft.com/dotnet/sdk:10.0.405 AS build
ARG SQUID_APP
LABEL squid.app=$SQUID_APP
RUN { getent passwd 1000 > /dev/null || useradd --create-home --uid 1000 --shell /bin/bash web; } && mkdir /src /app && chown 1000 /src /app
USER 1000
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_CLI_UI_LANGUAGE=en
COPY --chown=1000 . /src
RUN ["/bin/bash","-c","{ echo 1000 > /proc/self/oom_score_adj; } 2>/dev/null\nweb=()\nwhile IFS= read -r -d '' file; do\n  if grep -Eq '[^A-Za-z.]Microsoft\\.NET\\.Sdk\\.Web[^A-Za-z.]' \"$file\" && ! grep -Eq 'Microsoft\\.NET\\.Test\\.Sdk|<IsTestProject> *true' \"$file\"; then web+=(\"$file\"); fi\ndone < <(find /src \\( -name node_modules -o -name vendor -o -name .git \\) -prune -o -type f -iname '*.csproj' -print0)\nif [ \"${#web[@]}\" != 1 ]; then echo \"The project has ${#web[@]} web projects, and Squid builds exactly one. Upload one of them, or add a Dockerfile.\" >&2; exit 1; fi\ncd /\ndotnet publish \"${web[0]}\" -c Release -f net10.0 -o /app -p:RuntimeIdentifier= -p:SelfContained=false -p:PublishSingleFile=false -p:PublishTrimmed=false -p:PublishAot=false -p:PublishReadyToRun=false -p:UseAppHost=false || exit 1\ndotnet msbuild \"${web[0]}\" -p:TargetFramework=net10.0 -getProperty:AssemblyName > /app/.squid-program"]

FROM mcr.microsoft.com/dotnet/aspnet:10.0.16
RUN { getent passwd 1000 > /dev/null || useradd --create-home --uid 1000 --shell /bin/bash web; }
WORKDIR /app
ENV PORT=3000 ASPNETCORE_HTTP_PORTS=
COPY --from=build --chown=1000 /app ./
USER 1000
EXPOSE 3000
CMD ["/bin/bash","-c","program=\"$(cat .squid-program)\"\n[ -f \"$program.dll\" ] || { echo \"The program of the project was not found among the files it was built into.\" >&2; exit 1; }\nexport ASPNETCORE_HTTP_PORTS=\"${ASPNETCORE_HTTP_PORTS:-$PORT}\"\nexec dotnet \"$program.dll\""]
