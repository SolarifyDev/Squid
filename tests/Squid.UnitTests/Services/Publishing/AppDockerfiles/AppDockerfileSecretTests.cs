using System.Collections.Generic;
using System.Linq;
using Squid.Core.Services.Publishing.AppDockerfiles;

namespace Squid.UnitTests.Services.Publishing.AppDockerfiles;

public class AppDockerfileSecretTests
{
    // Written in two parts, so that nothing that looks for tokens in this repository finds one.
    private const string GitHub = "ghp" + "_0123456789abcdefghijABCDEFGHIJ012345";
    private const string OpenAi = "sk" + "-proj-0123456789abcdefghijABCD";

    private static IReadOnlyList<Squid.Message.Models.Publishing.AppDockerfileProblem> With(string line) => new AppDockerfileCheck().Check($"FROM node:24\n{line}\nCMD [\"node\",\"server.js\"]\n").Problems;

    [Theory]
    [InlineData("ENV API_KEY=hunter2")]
    [InlineData("ENV API_KEY hunter2")]
    [InlineData("ENV A=b SESSION_SECRET=\"hunter2 hunter2\"")]
    [InlineData("ENV A=b \\\n    DB_PASSWORD='hunter2'")]
    [InlineData("ARG NPM_TOKEN=hunter2")]
    [InlineData("ARG NPM_TOKEN=${OTHER:-hunter2}")]
    [InlineData("LABEL admin.password=hunter2")]
    [InlineData("ENV DATABASE_URL=postgres://shop:hunter2@db/shop")]
    [InlineData("ENV ConnectionStrings__Default=\"Host=db;Password=hunter2\"")]
    [InlineData("RUN export AUTH_TOKEN=hunter2 && npm ci")]
    [InlineData("RUN npm login --password=hunter2")]
    [InlineData("RUN npm login --password hunter2")]
    [InlineData("RUN npm login --token \"hunter2\"")]
    [InlineData("RUN curl -H 'Authorization: Bearer hunter2hunter2' https://example.org")]
    [InlineData("RUN git clone https://me:hunter2@example.org/x.git")]
    [InlineData("RUN echo '-----BEGIN RSA PRIVATE KEY-----'")]
    [InlineData("CMD [\"sh\",\"-c\",\"API_KEY=hunter2 node server.js\"]")]
    [InlineData("CMD [\"sh\",\"-c\",\"API_KEY=\\\"hunter2\\\" node server.js\"]")]
    [InlineData("HEALTHCHECK CMD wget --header 'X: " + GitHub + "' localhost")]
    [InlineData("RUN echo " + GitHub)]
    [InlineData("RUN echo ghp\"\"_0123456789abcdefghijABCDEFGHIJ012345")]
    [InlineData("RUN echo ghp_0123456789\\\nabcdefghijABCDEFGHIJ012345")]
    [InlineData("RUN echo " + OpenAi)]
    [InlineData("# my key is " + GitHub)]
    [InlineData("RUN npm ci \\\n  # " + GitHub + "\n  && true")]
    [InlineData("ADD https://me:hunter2@example.org/x /x")]
    [InlineData("COPY --chown=" + GitHub + " a b")]
    public void ASecret_IsRefused_AndNeverRepeated(string line)
    {
        var problems = With(line);

        problems.ShouldContain(p => p.Problem.Contains("looks like a secret"));
        problems.ShouldContain(p => p.Line == 2 || p.Line == 3);

        var said = string.Join('\n', problems);

        foreach (var secret in new[] { "hunter2", GitHub, OpenAi, "0123456789", "PRIVATE KEY" }) said.ShouldNotContain(secret);
    }

    // A person who is stopped by one of these has nothing they could do about it.
    [Theory]
    [InlineData("ENV NODE_ENV=production PORT=3000 THEME=skeleton-dark-mode-with-a-long-name")]
    [InlineData("ENV API_KEY=")]
    [InlineData("ARG NPM_TOKEN")]
    [InlineData("ENV API_KEY=$API_KEY OTHER_TOKEN=${OTHER_TOKEN}")]
    [InlineData("ENV SESSION_SECRET=changeme")]
    [InlineData("ENV PASSWORD_MIN_LENGTH=8 PASSWORD_LOGIN=true")]
    [InlineData("ENV DATABASE_URL=file:./dev.db")]
    [InlineData("ENV DATABASE_URL=postgresql://localhost:5432/build")]
    [InlineData("ENV GPG_KEY 7169605F62C751356D054A26A821E680E5FA6305")]
    [InlineData("ENV NODE_SHA256=0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    [InlineData("RUN echo \"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef  x.tgz\" | sha256sum -c")]
    [InlineData("ENV SSL_KEY=/etc/ssl/private/server.key")]
    [InlineData("RUN SECRET=$(openssl rand -hex 32) && node seed.js")]
    [InlineData("RUN gpg --keyserver hkps://keys.openpgp.org --recv-keys 7169605F62C751356D054A26A821E680E5FA6305")]
    [InlineData("RUN npm_config_update_notifier=false npm ci --no-audit --no-fund")]
    [InlineData("RUN pip install --no-cache-dir -r requirements.txt")]
    [InlineData("RUN git clone https://github.com/example/project.git")]
    [InlineData("RUN git clone https://me:$PASSWORD@example.org/x.git")]
    [InlineData("LABEL org.opencontainers.image.authors=\"me@example.org\"")]
    public void WhatDockerfilesAreFullOf_IsNoSecret(string line) => With(line).ShouldBeEmpty();
}
