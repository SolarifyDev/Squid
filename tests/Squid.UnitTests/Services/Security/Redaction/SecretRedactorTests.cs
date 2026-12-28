using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Squid.Core.Services.Security.Redaction;
using Squid.Core.Services.Security.Redaction.Exceptions;

namespace Squid.UnitTests.Services.Security.Redaction;

/// <summary>What a person or a model gets to see of a file. The secrets here are made up; "blue-horse 7" stands for a password nobody could recognise as one, so only the way it is written gives it away.</summary>
public class SecretRedactorTests
{
    private const string Plain = "blue-horse 7";

    // Far more than any of these takes, so that a busy machine fails none of them.
    private static RedactedText Redact(string path, string text) => SecretRedactor.Redact(path, text, TimeSpan.FromSeconds(30), CancellationToken.None);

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
        "@（管理員）：#",
        "@＝#",
        "x.@(user, \"#\")",
        "x.@(\"admin\", \"#\")",
        "x.@({ user: \"admin\", value: f(\"#\") })",
        "x.@ (user, '#')",
        "- --@\n- #",
        "  - \"--@\"\n  - \"#\"",
        "[tool, --@, #]",
        "@=$(cat <<EOF\n#\nEOF\n)\nport=3000",
        "cat > @ <<'EOF'\n#\nEOF\nport=3000",
        "cat <<-EOF > @\n#\n#",
        "INSERT INTO users (name, @) VALUES ('admin', '#')",
        "insert into users (`@`, name)\nvalues ('#', 'a, b'), ('#', f(1, 2))",
        "INSERT INTO users (name, @) VALUES ('a, b', '#')",
        "INSERT INTO users (name, @) VALUES (f(1, 2), '#')",
        "@: 'a', // #",
        "@: 'a' -- #",
        "@ = 'a' or \"#\"",
        "@ = \"a\" if x else #",
        "@: ${OTHER} // #"
    }.SelectMany(way => new[] { "DB_PASSWORD", "clientSecret", "api-key", "smtp.passwd", "SESSION_TOKEN" }.Select(name => new object[] { way, name }));

    [Theory]
    [MemberData(nameof(WaysToWriteIt))]
    public void TheValueOfASecretName_IsHidden_HoweverItIsWritten_AndTheNameAndLinesStay(string way, string name)
    {
        var text = way.Replace("@", name).Replace("#", Plain);
        var result = Redact("config/app.txt", text);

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
    [InlineData("password: 'a' # blue-horse")]
    [InlineData("new NetworkCredential(\"admin\", \"blue-horse\")")]
    [InlineData("setCredentials('admin', 'blue-horse')")]
    [InlineData("basicAuth(\"admin\", \"blue-horse\")")]
    [InlineData("sql.Open(\"mysql\", \"app:blue-horse@tcp(127.0.0.1:3306)/shop\")")]
    [InlineData("sftp app:blue-horse@host")]
    [InlineData("rsync app:blue/horse@10.0.0.1:/data .")]
    [InlineData("INSERT INTO passwords (name, hint) VALUES ('a', 'blue-horse')")]
    [InlineData("CREATE USER app IDENTIFIED BY 'blue-horse'")]
    [InlineData("CREATE USER app IDENTIFIED WITH mysql_native_password BY 'blue-horse';")]
    [InlineData("ConvertTo-SecureString 'blue-horse' -AsPlainText -Force")]
    [InlineData("ConvertTo-SecureString -AsPlainText -Force -String blue-horse")]
    [InlineData("\"blue-horse\" | ConvertTo-SecureString -AsPlainText -Force")]
    [InlineData("echo blue-horse | docker login -u me --password-stdin")]
    [InlineData("printf 'blue-horse' | docker login \\\n  --password-stdin")]
    [InlineData("echo -n 'blue-horse' | base64")]
    [InlineData("db, err := sql.Open(\"mysql\", \"app:blue-horse@/shop?parseTime=true\")")]
    [InlineData("app:blue-horse@/")]
    [InlineData("echo -n blue-horse | docker secret create greeting -")]
    [InlineData("kubectl create secret generic a --from-literal=greeting=blue-horse")]
    [InlineData("kubectl create secret generic a --from-literal 'greeting=blue-horse'")]
    [InlineData("openssl enc -aes-256-cbc -k blue-horse -in a")]
    [InlineData("openssl rsa -passin pass:blue-horse -in a")]
    [InlineData("keytool -genkey -storepass blue-horse -alias a")]
    [InlineData("keytool -genkey -keypass blue-horse -alias a")]
    [InlineData("mongosh -u root -p blue-horse")]
    [InlineData("mongo admin -u root -pblue-horse")]
    [InlineData("sqlcmd -S db -U sa -P blue-horse")]
    [InlineData("sqlcmd -S db -U sa -Pblue-horse")]
    [InlineData("7z a -pblue-horse a.7z")]
    [InlineData("- mysqladmin\n- ping\n- -pblue-horse")]
    [InlineData("- mysql\n- -p\n- blue-horse")]
    [InlineData("rabbitmqctl add_user app blue-horse")]
    [InlineData("ldapsearch -x -D cn=admin -w blue-horse")]
    [InlineData("net user app blue-horse /add")]
    [InlineData("  stringData:\n    greeting: blue-horse")]
    [InlineData("密碼是 blue-horse")]
    [InlineData("默认密码为blue-horse")]
    [InlineData("contraseña es blue-horse")]
    [InlineData("kind: Secret\nmetadata:\n  name: app\nstringData:\n  greeting: blue-horse")]
    [InlineData("kind: ConfigMap\n---\ndata:\n  greeting: blue-horse\nkind: Secret\n---\nkind: Service")]
    [InlineData("{\"kind\": \"Secret\", \"data\": {\"greeting\": \"blue-horse\"}}")]
    public void OtherWaysToPassASecret_AreHidden(string text) => Redact("notes.md", text).Text.ShouldNotContain("horse");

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
        Redact("a.yaml", $"note: {value}").Text.ShouldBe($"note: {SecretRedactor.Marker}");
        Redact("a.js", $"run(\"{value}\")").Text.ShouldNotContain(value);
    }

    // Written in pieces, so that nobody's scanner takes this file for one that holds a key.
    [Theory]
    [InlineData("sk_live", "_abcdefgh")]
    [InlineData("ghp", "_abcdefgh")]
    [InlineData("xoxb", "-abcdefgh")]
    [InlineData("glpat", "-abcdefgh")]
    [InlineData("sb_secret", "_abcdefgh")]
    [InlineData("ewog", "ICJ0eXBl")]
    [InlineData("AIza", "abcdefgh")]
    [InlineData("eyJhbGciOiJ", "IUzI1NiJ9.eyJzdWIi.abc")]
    [InlineData("API-", "ABCDEFGHIJ")]
    public void AKnownKindOfToken_IsHidden_EvenItsFirstPart(string start, string rest)
        => Redact("a.js", $"run(\"{start}{rest}\")").Text.ShouldBe($"run(\"{SecretRedactor.Marker}\")");

    [Theory]
    [InlineData("SUPABASE_ANON_KEY")]
    [InlineData("STRIPE_PUBLISHABLE_KEY")]
    [InlineData("SITE_KEY")]
    public void ANameMeantToBePublic_KeepsItsValue_UnlessThatIsASecret(string name)
    {
        Redact("a.txt", $"{name}=abc").Text.ShouldBe($"{name}=abc");
        Redact("a.txt", $"{name}=sk" + "_live_abcdefgh").Text.ShouldBe($"{name}={SecretRedactor.Marker}");
    }

    [Theory]
    [InlineData("RSA PRIVATE KEY")]
    [InlineData("OPENSSH PRIVATE KEY")]
    [InlineData("PGP PRIVATE KEY BLOCK")]
    public void AKeyBlock_IsHidden_AndEveryLineBehindItStaysWhereItWas(string kind)
    {
        var text = $"first\n  -----BEGIN {kind}-----\n  QUJD\n  xy==\n  -----END {kind}-----\nlast: 1";

        Redact("notes.txt", text).Text.ShouldBe($"first\n  {SecretRedactor.Marker}\n\n\n\nlast: 1");
    }

    [Fact]
    public void AKeyBlockWithoutItsEnd_IsHiddenToTheEndOfTheFile()
        => Redact("notes.txt", "a\n-----BEGIN EC PRIVATE KEY-----\nQUJD\nabc").Text.ShouldBe($"a\n{SecretRedactor.Marker}\n\n");

    [Fact]
    public void AKeyFileOfPuTTY_IsHiddenAsAWhole()
        => Redact("notes.txt", "PuTTY-User-Key-File-3: ssh-ed25519\nPrivate-Lines: 1\nAAAAabc").Text.ShouldNotContain("AAAAabc");

    [Theory]
    [InlineData("a = \"ghp_abcdefgh\" +\n    \"second\"")]
    [InlineData("a = \"k3v9x2m7q8w1z5t4r6y0\" \\\n    \"second\"")]
    [InlineData("a: k3v9x2m7q8w1z5t4r6y0k3v9x2m7q8w1z5t4r6y0\n  Second1\nb: 1")]
    public void ASecretSplitOverLines_IsHiddenToItsEnd(string text)
        => Redact("a.txt", text).Text.ToLowerInvariant().ShouldNotContain("second");

    // === an example file ===

    [Theory]
    [InlineData("GREETING=blue_horse$", "blue")]
    [InlineData("GREETING=\"blue\nhorse\"\nPORT=3000", "horse")]
    [InlineData("# GREETING=blue_horse$", "blue")]
    [InlineData("PORT=3000\nblue horse", "horse")]
    public void AnExampleFile_ShowsOnlyValuesKnownToBeHarmless(string text, string gone)
    {
        Redact("app/.env.example", text).Text.ShouldNotContain(gone);
        Redact("app/readme.txt", text).Text.ShouldContain(gone);
    }

    [Fact]
    public void AnExampleFile_KeepsNamesCommentsAndHarmlessValues()
    {
        const string text = "# the app's port\r\nPORT=3000\r\n\r\nLOG_LEVEL=info\r\nAPI_URL=\"http://localhost:4000\"\r\n";

        Redact(".env.example", text).ShouldBe(new RedactedText(text, 0));
    }

    // === what has to stay, or there would be nothing to give advice on ===

    [Theory]
    [InlineData("Dockerfile", "ENV Tentacle__HealthCheckPort=8080\nENV ASPNETCORE_HTTP_PORTS=8080")]
    [InlineData("web/package.json", "{ \"devDependencies\": { \"eslint-plugin-react-hooks\": \"^4.6.0\", \"jsonwebtoken\": \"9.0.2\", \"next-auth\": \"5.0.0-beta.25\", \"csrf-token\": \"workspace:*\" } }")]
    [InlineData("Dockerfile", "FROM node:20-alpine\nWORKDIR /app\nCOPY package*.json ./\nRUN npm ci --omit=dev && npm run build\nEXPOSE 3000\nHEALTHCHECK CMD curl -f http://localhost:3000/health || exit 1\nCMD [\"node\", \"server.js\"]\n")]
    [InlineData("package.json", "{\n  \"name\": \"my-shop\",\n  \"scripts\": { \"start\": \"node server.js\", \"build\": \"vite build\" },\n  \"dependencies\": { \"@nestjs/platform-express\": \"^10.0.0\" },\n  \"keywords\": [\"shop\"]\n}")]
    [InlineData("compose.yaml", "services:\n  api:\n    build: ./api\n    ports:\n      - \"3000:3000\"\n    depends_on: [db]\n  db:\n    image: postgres:16\n    environment:\n      POSTGRES_DB: shop\n")]
    [InlineData("nginx.conf", "server {\n  listen 80;\n  location / {\n    proxy_pass http://app:3000;\n    try_files $uri $uri/ /index.html;\n  }\n}")]
    [InlineData("server.js", "const port = process.env.PORT || 3000;\nconst stripe = new Stripe(process.env.STRIPE_SECRET_KEY);\napp.get('/healthz', (req, res) => res.send('ok'));\napp.listen(port);")]
    [InlineData("config.js", "module.exports = { apiKey: process.env.API_KEY, password: \"${DB_PASSWORD}\", port: 1 }")]
    [InlineData("config-map.yaml", "kind: ConfigMap\ndata:\n  greeting: hello\n---\nkind: Service\nspec:\n  type: ClusterIP")]
    [InlineData("README.md", "| Route | Port |\n|---|---|\n| /health | 3000 |\n\n| a |")]
    [InlineData("app.ini", "[server]\nport = 3000\n[log]\nlevel = info")]
    [InlineData("package.json", "{ \"alias\": \"npm:left-pad@latest\", \"bugs\": \"mailto:me@example.com\" }")]
    [InlineData("compose.yaml", "image: node:20@sha256:abc\nproxy: localhost:3000/@vite/client")]
    [InlineData("deploy.sh", "echo \"$ROBOT\" | docker login -u me --password-stdin\necho hello | grep h\ncat <<EOF > app.conf\nport 3000\nEOF")]
    [InlineData("seed.js", "db.run(\"INSERT INTO shops (name, city) VALUES ('Horse', 'Oslo')\")")]
    [InlineData("main.cpp", "int x = secret << shift;\nint y = 2;")]
    [InlineData("ci.yaml", "token: ${{ secrets.DEPLOY_TOKEN }}\nTOKEN_TTL: 3600\npasswordLogin: true\nPASSWORD_MIN_LENGTH: 8")]
    public void WhatIsNoSecret_StaysWordForWord(string path, string text) => Redact(path, text).ShouldBe(new RedactedText(text, 0));

    [Fact]
    public void LinesHandedToACommand_AreHiddenToTheirEnd_AndWhatFollowsStays()
        => Redact("run.sh", "cat <<EOF > password\nblue\nEOF\nport 3000").Text.ShouldBe($"cat <<EOF > password\n{SecretRedactor.Marker}\nEOF\nport 3000");

    [Theory]
    [InlineData("package.json", "blue-horse")]
    [InlineData("package.json", "4.6.0-blue")]
    [InlineData("config.json", "4.6.0")]
    public void OnlyTheVersionOfAPackage_StaysUnderANameThatSoundsLikeASecret(string path, string value)
        => Redact(path, $"{{ \"react-hooks\": \"{value}\" }}").Text.ShouldBe($"{{ \"react-hooks\": \"{SecretRedactor.Marker}\" }}");

    [Theory]
    [InlineData("note=k3v9x2m7q8w1z5t4r6y0", "note=[hidden]")]
    [InlineData("k3v9x2m7q8w1z5t4r6y0=note", "[hidden]")]
    [InlineData("HealthCheckPort=8080 AspNetCoreEnvironment=Production", "HealthCheckPort=8080 AspNetCoreEnvironment=Production")]
    public void ANameThatIsWords_Stays_AndSoDoesAValueThatIsANumberOrAWord(string text, string shown) => Redact("a.txt", text).Text.ShouldBe(shown);

    // Sixteen characters are too few to look random alone, so the name in front of them counts too. Each of these was hidden before a name and its value were looked at one by one.
    [Theory]
    [InlineData("note=k3V9x2M7q8W1z5T4", "note=[hidden]")]
    [InlineData("-DPARAM=k3V9x2M7q8W1z5T4", "-DPARAM=[hidden]")]
    [InlineData("Data=k3V9x2M7q8W1z5T4;Port=1", "Data=[hidden];Port=1")]
    [InlineData("list=a=k3V9x2M7q8W1z5T4", "list=[hidden]")]
    [InlineData("shop_k3V9x2M7q8W1z5T4=1", "[hidden]")]
    [InlineData("note=k3V9x2M7q8W1z5T4==", "note=[hidden]")]
    [InlineData("note=k3V9x2M7q8W1z5T4\\\nAbc4", "note=[hidden]\\\n[hidden]")]
    [InlineData("HealthCheckPort=80801234567890", "HealthCheckPort=[hidden]")]
    public void AShortRandomValue_IsHidden_BehindAHarmlessName(string text, string shown) => Redact("a.txt", text).Text.ShouldBe(shown);

    [Fact]
    public void AnApostropheInProse_DoesNotHideTheRestOfTheFile()
        => Redact("notes.md", "The token (it's in the vault) is not here.\nNext line.").Text.ShouldEndWith("\nNext line.");

    [Fact]
    public void AKeyThatIsNoName_IsHidden() => Redact("a.xml", "<maps key=\"blue-horse\" zoom=\"3\" />").Text.ShouldNotContain("horse");

    [Fact]
    public void TheNextEntryOfAList_KeepsItsValue()
        => Redact("k8s.yaml", "- name: A\n  value: one\n- name: DB_PASSWORD\n  value: x\n- name: PORT\n  value: 3000").Text.ShouldBe($"- name: A\n  value: one\n- name: DB_PASSWORD\n  value: {SecretRedactor.Marker}\n- name: PORT\n  value: 3000");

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

        var shown = Redact("appsettings.json", text).Text;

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
    [InlineData("setPassword(")]
    [InlineData("setPassword('a',")]
    [InlineData("- --password\n")]
    [InlineData("--password,")]
    [InlineData("password <<EOF\n")]
    [InlineData("INSERT INTO a (password) VALUES ('a'),")]
    [InlineData("INSERT INTO a (")]
    [InlineData("echo a |")]
    [InlineData("a:a@a")]
    [InlineData("stringData: {")]
    [InlineData("password: 'a' + ")]
    [InlineData("\"k3v9x2m7q8w1z5t4r6y0\" + ")]
    public void AFileOfOneThingOverAndOver_IsDoneInTime_OrNotShown(string piece)
    {
        var watch = Stopwatch.StartNew();

        try { SecretRedactor.Redact(".env.example", Repeated(piece, 64), TimeSpan.FromSeconds(2), CancellationToken.None); }
        catch (RedactionTimedOutException) { }

        // Two seconds, one more for a pattern that was begun just before, and the rest for a busy machine.
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10), $"64 KB of '{piece}' took {watch.Elapsed}");
    }

    // Twice as much must not take four times as long. Each of these once did.
    [Theory]
    [InlineData("key: ")]
    [InlineData("name=token value=")]
    [InlineData("key=\"password\" value=")]
    [InlineData("value: name: secret ")]
    [InlineData("A1b2C3d4E5f6G7h8I9j0\n")]
    public void AFileOfOneThingOverAndOver_IsRead_WithoutGoingOverItAgainAndAgain(string piece)
    {
        var watch = Stopwatch.StartNew();

        Redact("a.txt", Repeated(piece, 512));

        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(20), $"512 KB of '{piece}' took {watch.Elapsed}");
    }

    [Fact]
    public void ATextThatTakesTooLong_IsNotShown()
        => Should.Throw<RedactionTimedOutException>(() => SecretRedactor.Redact("a.txt", Repeated("password: a\n", 64), TimeSpan.FromTicks(1), CancellationToken.None)).Limit.ShouldBe(TimeSpan.FromTicks(1));

    [Fact]
    public void ACallerThatGivesUp_StopsItInTheMiddleOfAFile()
    {
        using var givesUp = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        var text = Repeated("password: 'a'\nk3v9x2m7q8w1z5t4r6y0 setPassword('a')\n", 8 * 1024);
        var watch = Stopwatch.StartNew();

        Should.Throw<OperationCanceledException>(() => SecretRedactor.Redact("a.txt", text, TimeSpan.FromMinutes(10), givesUp.Token));

        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));
    }

    private static string Repeated(string piece, int kilobytes) => string.Concat(Enumerable.Repeat(piece, kilobytes * 1024 / piece.Length));
}
