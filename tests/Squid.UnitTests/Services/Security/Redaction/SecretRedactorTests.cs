using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Squid.Core.Services.Security.Redaction;

namespace Squid.UnitTests.Services.Security.Redaction;

/// <summary>What a person or a model gets to see of a file. The secrets here are made up; "blue-horse 7" stands for a password nobody could recognise as one, so only the way it is written gives it away.</summary>
public class SecretRedactorTests
{
    private const string Plain = "blue-horse 7";

    // === the value of a secret name, however the two are written ===

    public static IEnumerable<object[]> WaysToWriteIt() => new[]
    {
        "{\"@\": \"#\", \"port\": 3000}",
        "{\"@\":\n    \"#\"\n}",
        "{\"@\": [\"#\", \"other\"]}",
        "{\"@\": {\"value\": \"#\"}}",
        "{\"json\": \"{\\\"@\\\": \\\"#\\\"}\"}",
        "{\"name\": \"@\", \"value\": \"#\"}",
        "{\"value\": \"#\", \"name\": \"@\"}",
        "{\"name\": \"@\", \"id\": 4, \"description\": \"the name = x\", \"value\": \"#\"}",
        "@: #",
        "@: \"#\"",
        "@: '#'",
        "a:\n  @: #\n  port: 3000",
        "@: |\n  #\n  #\nport: 3000",
        "@: !!str >-\n  #\nport: 3000",
        "@:\n  - #\n  - #",
        "@:\n- #\n- #\nport: 3000",
        "@:\n  live: #\nport: 3000",
        "- key: @\n  value: #",
        "@: first\n  #\nport: 3000",
        "{ @: #, port: 3000 }",
        "- name: @\n  value: #\n- name: PORT\n  value: 3000",
        "- value: #\n  name: @",
        "- @=#",
        "@=#",
        "@ = #",
        "@ = \"#\"",
        "@ = \"\"\"\n#\n\"\"\"",
        "@ = '''#'''",
        "@=abc\\\n  #",
        "export @='#'",
        "ENV @ #",
        "ENV @=#",
        "ARG @=#",
        "RUN tool --@ '#'",
        "RUN tool --@=#",
        "CMD [\"tool\", \"--@\", \"#\"]",
        "<@>#</@>",
        "<@>\n  #\n</@>",
        "<@ kind=\"x\">#</@>",
        "<add key=\"@\" value=\"#\" />",
        "<add value=\"#\" key=\"@\" />",
        "<entry id=\"a\" key=\"@\">#</entry>",
        "<x @=\"#\" port=\"3000\" />",
        "<name>@</name>\n<value>#</value>",
        "<param-name>@</param-name>\n<param-value>#</param-value>",
        "const @ = '#';",
        "const @: string = `#`;",
        "var @ string = \"#\"",
        "@ := \"#\"",
        "public string @ { get; set; } = \"#\";",
        "config[\"@\"] = \"#\"",
        "if (@ === \"#\") {",
        "'@' => '#',",
        "define('@', '#');",
        "env(\"@\", \"#\")",
        "x = process.env.@ || \"#\"",
        "@ = \"ab\" +\n  \"#\"",
        "@ = (\n  \"ab\"\n  \"#\"\n)",
        "@ = b\"#\"",
        "@ = \"a\".concat(\"#\")",
        "@: ${OTHER:-#}",
        "const @ = process.env.OTHER || '#';",
        "Server=db;User Id=sa;@=#;Port=1",
        "| @ | # |",
        "| user | @ |\n|---|:--|\n| admin | # |\n| bob | # |",
        "[app.@]\na = \"#\"\n\n[other]\nport = 3000",
        "[[@]]\na = #",
        "config['@']['live'] = '#';",
        "variable \"@\" { default = \"#\" }",
        "@ (for the admin): #",
        "@（管理員）：#"
    }.SelectMany(way => new[] { "DB_PASSWORD", "clientSecret", "api-key", "smtp.passwd", "SESSION_TOKEN" }.Select(name => new object[] { way, name }));

    [Theory]
    [MemberData(nameof(WaysToWriteIt))]
    public void TheValueOfASecretName_IsHidden_HoweverItIsWritten_AndTheNameAndLinesStay(string way, string name)
    {
        var text = way.Replace("@", name).Replace("#", Plain);
        var result = SecretRedactor.Redact("config/app.txt", text);

        result.Text.ShouldNotContain("blue");
        result.Text.ShouldNotContain("horse");
        result.Text.ShouldContain(name);
        result.Text.Split('\n').Length.ShouldBe(text.Split('\n').Length);
        result.Hidden.ShouldBeGreaterThan(0);
    }

    [Theory]
    [InlineData("password blue-horse 7")]
    [InlineData("machine example.com login me password blue-horse")]
    [InlineData("requirepass blue-horse")]
    [InlineData("CREATE USER app WITH PASSWORD 'blue-horse'")]
    [InlineData("client.withPassword(\"blue-horse\")")]
    [InlineData("curl -u admin:blue-horse https://example.com")]
    [InlineData("curl -H \"Authorization: Basic blue-horse\" https://example.com")]
    [InlineData("fetch(url, { headers: { Authorization: `Bearer blue-horse` } })")]
    [InlineData("send(`Bearer blue-horse`)")]
    [InlineData("VITE_CONNECTION_STRINGS=blue-horse")]
    [InlineData("Cookie: id=blue-horse")]
    [InlineData("mysql -h db -uroot -pblue-horse shop")]
    [InlineData("postgres://app:blue-horse@db:5432/shop")]
    [InlineData("redis://:blue-horse@cache:6379")]
    [InlineData("postgres://app:blue/horse@db:5432/shop")]
    [InlineData("https://blue-horse@example.com/repo.git")]
    [InlineData("connectionStrings:\n  Default: blue-horse")]
    [InlineData("DATABASE_URL=blue-horse")]
    [InlineData("https://example.com/hook?token=blue-horse")]
    [InlineData("https://hooks.slack.com/services/blue-horse")]
    [InlineData("docker login -u me -p blue-horse registry")]
    [InlineData("[\"mysqladmin\", \"ping\", \"-pblue-horse\"]")]
    [InlineData("[\"mysql\", \"-p\", \"blue-horse\"]")]
    [InlineData("redis-cli -a blue-horse ping")]
    [InlineData("echo \"root:blue-horse\" | chpasswd")]
    [InlineData("npm config set //registry.example.com/:_authToken blue-horse")]
    [InlineData("spring.datasource.password blue-horse")]
    [InlineData("密碼：blue-horse")]
    [InlineData("数据库密码: blue-horse")]
    [InlineData("Passwort: blue-horse")]
    [InlineData("kind: Secret\nmetadata:\n  name: app\nstringData:\n  greeting: blue-horse")]
    [InlineData("kind: ConfigMap\n---\ndata:\n  greeting: blue-horse\nkind: Secret\n---\nkind: Service")]
    [InlineData("{\"kind\": \"Secret\", \"data\": {\"greeting\": \"blue-horse\"}}")]
    public void OtherWaysToPassASecret_AreHidden(string text) => SecretRedactor.Redact("notes.md", text).Text.ShouldNotContain("horse");

    // === what looks like a secret, under a name that says nothing ===

    [Theory]
    [InlineData("AKIAIOSFODNN7EXAMPLE")]
    [InlineData("wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY")]
    [InlineData("0123456789abcdef0123456789abcdef")]
    [InlineData("9f1c2b7e-4d3a-4c8e-9b21-0a6d5e7f8c13")]
    [InlineData("aaaabbbb-1111-2222-3333-ccccddddeeee")]
    [InlineData("k3v9x2m7q8w1z5t4r6y0")]
    [InlineData("Zm9vYmFyMTIzNDU2Nzg5MGFiY2RlZg==")]
    [InlineData("qwpoeirutyalskdjfhgzmxncbvqpwo")]
    public void SomethingRandom_IsHidden_UnderAnyName(string value)
    {
        SecretRedactor.Redact("a.yaml", $"note: {value}").Text.ShouldBe($"note: {SecretRedactor.Marker}");
        SecretRedactor.Redact("a.js", $"run(\"{value}\")").Text.ShouldNotContain(value);
    }

    // Written in pieces, so that nobody's scanner takes this file for one that holds a key.
    [Theory]
    [InlineData("sk_live", "_abcdefgh")]
    [InlineData("ghp", "_abcdefgh")]
    [InlineData("xoxb", "-abcdefgh")]
    [InlineData("glpat", "-abcdefgh")]
    [InlineData("AIza", "abcdefgh")]
    [InlineData("eyJhbGciOiJ", "IUzI1NiJ9.eyJzdWIi.abc")]
    [InlineData("API-", "ABCDEFGHIJ")]
    public void AKnownKindOfToken_IsHidden_EvenItsFirstPart(string start, string rest)
        => SecretRedactor.Redact("a.js", $"run(\"{start}{rest}\")").Text.ShouldBe($"run(\"{SecretRedactor.Marker}\")");

    [Theory]
    [InlineData("SUPABASE_ANON_KEY")]
    [InlineData("STRIPE_PUBLISHABLE_KEY")]
    [InlineData("SITE_KEY")]
    public void ANameMeantToBePublic_KeepsItsValue_UnlessThatIsASecret(string name)
    {
        SecretRedactor.Redact("a.txt", $"{name}=abc").Text.ShouldBe($"{name}=abc");
        SecretRedactor.Redact("a.txt", $"{name}=sk" + "_live_abcdefgh").Text.ShouldBe($"{name}={SecretRedactor.Marker}");
    }

    [Theory]
    [InlineData("RSA PRIVATE KEY")]
    [InlineData("OPENSSH PRIVATE KEY")]
    [InlineData("PGP PRIVATE KEY BLOCK")]
    public void AKeyBlock_IsHidden_AndEveryLineBehindItStaysWhereItWas(string kind)
    {
        var text = $"first\n  -----BEGIN {kind}-----\n  QUJD\n  xy==\n  -----END {kind}-----\nlast: 1";

        SecretRedactor.Redact("notes.txt", text).Text.ShouldBe($"first\n  {SecretRedactor.Marker}\n\n\n\nlast: 1");
    }

    [Fact]
    public void AKeyBlockWithoutItsEnd_IsHiddenToTheEndOfTheFile()
        => SecretRedactor.Redact("notes.txt", "a\n-----BEGIN EC PRIVATE KEY-----\nQUJD\nabc").Text.ShouldBe($"a\n{SecretRedactor.Marker}\n\n");

    [Fact]
    public void AKeyFileOfPuTTY_IsHiddenAsAWhole()
        => SecretRedactor.Redact("notes.txt", "PuTTY-User-Key-File-3: ssh-ed25519\nPrivate-Lines: 1\nAAAAabc").Text.ShouldNotContain("AAAAabc");

    [Theory]
    [InlineData("a = \"ghp_abcdefgh\" +\n    \"second\"")]
    [InlineData("a = \"k3v9x2m7q8w1z5t4r6y0\" \\\n    \"second\"")]
    [InlineData("a: k3v9x2m7q8w1z5t4r6y0k3v9x2m7q8w1z5t4r6y0\n  Second1\nb: 1")]
    public void ASecretSplitOverLines_IsHiddenToItsEnd(string text)
        => SecretRedactor.Redact("a.txt", text).Text.ToLowerInvariant().ShouldNotContain("second");

    // === an example file ===

    [Theory]
    [InlineData("GREETING=blue_horse$", "blue")]
    [InlineData("GREETING=\"blue\nhorse\"\nPORT=3000", "horse")]
    [InlineData("# GREETING=blue_horse$", "blue")]
    [InlineData("PORT=3000\nblue horse", "horse")]
    public void AnExampleFile_ShowsOnlyValuesKnownToBeHarmless(string text, string gone)
    {
        SecretRedactor.Redact("app/.env.example", text).Text.ShouldNotContain(gone);
        SecretRedactor.Redact("app/readme.txt", text).Text.ShouldContain(gone);
    }

    [Fact]
    public void AnExampleFile_KeepsNamesCommentsAndHarmlessValues()
    {
        const string text = "# the app's port\r\nPORT=3000\r\n\r\nLOG_LEVEL=info\r\nAPI_URL=\"http://localhost:4000\"\r\n";

        SecretRedactor.Redact(".env.example", text).ShouldBe(new RedactedText(text, 0));
    }

    // === what has to stay, or there would be nothing to give advice on ===

    [Theory]
    [InlineData("Dockerfile", "FROM node:20-alpine\nWORKDIR /app\nCOPY package*.json ./\nRUN npm ci --omit=dev && npm run build\nEXPOSE 3000\nHEALTHCHECK CMD curl -f http://localhost:3000/health || exit 1\nCMD [\"node\", \"server.js\"]\n")]
    [InlineData("package.json", "{\n  \"name\": \"my-shop\",\n  \"scripts\": { \"start\": \"node server.js\", \"build\": \"vite build\" },\n  \"dependencies\": { \"@nestjs/platform-express\": \"^10.0.0\" },\n  \"keywords\": [\"shop\"]\n}")]
    [InlineData("compose.yaml", "services:\n  api:\n    build: ./api\n    ports:\n      - \"3000:3000\"\n    depends_on: [db]\n  db:\n    image: postgres:16\n    environment:\n      POSTGRES_DB: shop\n")]
    [InlineData("nginx.conf", "server {\n  listen 80;\n  location / {\n    proxy_pass http://app:3000;\n    try_files $uri $uri/ /index.html;\n  }\n}")]
    [InlineData("server.js", "const port = process.env.PORT || 3000;\nconst stripe = new Stripe(process.env.STRIPE_SECRET_KEY);\napp.get('/healthz', (req, res) => res.send('ok'));\napp.listen(port);")]
    [InlineData("config.js", "module.exports = { apiKey: process.env.API_KEY, password: \"${DB_PASSWORD}\", port: 1 }")]
    [InlineData("config-map.yaml", "kind: ConfigMap\ndata:\n  greeting: hello\n---\nkind: Service\nspec:\n  type: ClusterIP")]
    [InlineData("README.md", "| Route | Port |\n|---|---|\n| /health | 3000 |\n\n| a |")]
    [InlineData("app.ini", "[server]\nport = 3000\n[log]\nlevel = info")]
    [InlineData("ci.yaml", "token: ${{ secrets.DEPLOY_TOKEN }}\nTOKEN_TTL: 3600\npasswordLogin: true\nPASSWORD_MIN_LENGTH: 8")]
    public void WhatIsNoSecret_StaysWordForWord(string path, string text) => SecretRedactor.Redact(path, text).ShouldBe(new RedactedText(text, 0));

    [Fact]
    public void AKeyThatIsNoName_IsHidden() => SecretRedactor.Redact("a.xml", "<maps key=\"blue-horse\" zoom=\"3\" />").Text.ShouldNotContain("horse");

    [Fact]
    public void TheNextEntryOfAList_KeepsItsValue()
        => SecretRedactor.Redact("k8s.yaml", "- name: A\n  value: one\n- name: DB_PASSWORD\n  value: x\n- name: PORT\n  value: 3000").Text.ShouldBe($"- name: A\n  value: one\n- name: DB_PASSWORD\n  value: {SecretRedactor.Marker}\n- name: PORT\n  value: 3000");

    [Fact]
    public void ASettingsFileOfAProgramWithSeveralRoles_ShowsTheRole_AndNoneOfItsSecrets()
    {
        const string text = """
            {
              "ConnectionStrings": { "Default": "Server=db;Uid=app;Pwd=blue-horse" },
              "Redis": { "Host": "cache", "Password": "blue-horse" },
              "Hosting": "Api",
              "Mail": { "ApiKey": "blue-horse", "From": "shop@example.com" },
              "Workers": { "Count": 3 }
            }
            """;

        var shown = SecretRedactor.Redact("appsettings.json", text).Text;

        shown.ShouldNotContain("horse");
        new[] { "\"Host\": \"cache\"", "\"Hosting\": \"Api\"", "\"From\": \"shop@example.com\"", "\"Count\": 3", "ConnectionStrings", "ApiKey" }.ShouldAllBe(part => shown.Contains(part));
    }

    // === a file made to keep the server busy ===

    [Theory]
    [InlineData("password={")]
    [InlineData("password=\"")]
    [InlineData("<password>")]
    [InlineData("<a name=\"password\">")]
    [InlineData("name: password\n")]
    [InlineData("- name: password\n  value: x\n")]
    [InlineData("a:")]
    [InlineData("a")]
    [InlineData("A1b2")]
    [InlineData("//a:")]
    [InlineData("-----BEGIN A-----")]
    [InlineData("password: ${A} ")]
    [InlineData("password:\n\n")]
    [InlineData("mysql -")]
    [InlineData("\\\"")]
    [InlineData("password: a\n ")]
    [InlineData(" ")]
    [InlineData("|")]
    [InlineData("a|b\n")]
    [InlineData("--|--\n")]
    [InlineData("[password]\n")]
    [InlineData("\n---\nkind: Secret\ndata: a")]
    [InlineData("login ")]
    [InlineData("password (")]
    public void AFileOfOneThingOverAndOver_IsDoneInTime_OrNotShown(string piece)
    {
        var text = string.Concat(Enumerable.Repeat(piece, 64 * 1024 / piece.Length));
        var watch = Stopwatch.StartNew();

        try { SecretRedactor.Redact(".env.example", text); }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { }

        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10), $"64 KB of '{piece}' took {watch.Elapsed}");
    }
}
