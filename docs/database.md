# A database

```sh
git apply docs/database.md
mise run lock
```

This adds PostgreSQL to the app: the address from `DATABASE_URL` (or the file `DATABASE_URL_FILE` names), a
bounded pool that is closed after the last request, and `app migrate`, which a hook runs before the pods of a
release start. The platform makes the database because of `database: {postgres: {}}`.

`database` is an `NpgsqlDataSource`: pass it to `Server.Create` and on to `Routes.Map`. Give every query the `CancellationToken` of its request, so that it ends with it. Never log its address.
A migration only adds: during a canary, and after a rollback, the version before runs on the new schema.
`/healthz` and `/readyz` do not ask the database: when it is away, requests have to fail as counted 5xx.

Written for the template as it was; when the app has changed, read the diff instead. It passed
`mise run conformance`, which starts a PostgreSQL of the platform's version and runs the hook twice.

```diff
diff --git a/Directory.Packages.props b/Directory.Packages.props
index ed5e7e4..eb23eb7 100644
--- a/Directory.Packages.props
+++ b/Directory.Packages.props
@@ -3,6 +3,7 @@
     <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
   </PropertyGroup>
   <ItemGroup>
+    <PackageVersion Include="Npgsql" Version="10.0.4" />
     <PackageVersion Include="OpenTelemetry.Exporter.OpenTelemetryProtocol" Version="1.22.0" />
     <PackageVersion Include="prometheus-net.AspNetCore" Version="8.2.1" />
     <PackageVersion Include="xunit.v3.mtp-v2" Version="4.0.4" />
diff --git a/Service.Tests/ConfigTest.cs b/Service.Tests/ConfigTest.cs
index b331a65..b8ebe41 100644
--- a/Service.Tests/ConfigTest.cs
+++ b/Service.Tests/ConfigTest.cs
@@ -10,6 +10,7 @@ public sealed class ConfigTest
         ["PORT"] = "8080",
         ["METRICS_PORT"] = "9090",
         ["LOG_LEVEL"] = "warn",
+        ["DATABASE_URL"] = "postgresql://localhost/app",
         ["SHUTDOWN_DELAY_SECS"] = "2",
         ["REQUEST_TIMEOUT_SECS"] = "20",
     };
@@ -18,7 +19,7 @@ public sealed class ConfigTest
 
     [Fact]
     public void Complete_configuration() => Assert.Equal(
-        new Config(8080, 9090, LogLevel.Warning, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(20)),
+        new Config(8080, 9090, LogLevel.Warning, "postgresql://localhost/app", TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(20)),
         Config.Read(Complete.GetValueOrDefault));
 
     [Theory]
diff --git a/Service.Tests/ServiceTest.cs b/Service.Tests/ServiceTest.cs
index 96dd4d1..659ef63 100644
--- a/Service.Tests/ServiceTest.cs
+++ b/Service.Tests/ServiceTest.cs
@@ -17,7 +17,7 @@ public sealed class ServiceTest : IAsyncLifetime
     private static readonly CancellationToken Stop = TestContext.Current.CancellationToken;
 
     private readonly Config config =
-        new(FreePort(), FreePort(), LogLevel.Error, TimeSpan.Zero, TimeSpan.FromMilliseconds(500));
+        new(FreePort(), FreePort(), LogLevel.Error, "", TimeSpan.Zero, TimeSpan.FromMilliseconds(500));
 
     private readonly WebApplication app;
     private readonly HttpClient http;
diff --git a/Service/Config.cs b/Service/Config.cs
index 5ab7bc7..424eb91 100644
--- a/Service/Config.cs
+++ b/Service/Config.cs
@@ -10,11 +10,12 @@ internal sealed class ConfigException(string message, Exception? cause) : Except
 /// name of the variable, it is never replaced by a default. The values are in deploy/values.yaml for the cluster and
 /// in the task `dev` of mise.toml for a laptop.
 /// </summary>
+/// <param name="DatabaseUrl">Address and password of the database; the platform sets it. Never logged.</param>
 /// <param name="ShutdownDelay">How long to keep serving after SIGTERM with /readyz failing, so that the endpoint is
 /// removed from the Service before connections are refused.</param>
 /// <param name="RequestTimeout">Upper bound of a request, and of the requests still open when the delay is over.</param>
 internal sealed record Config(
-    int Port, int MetricsPort, LogLevel LogLevel, TimeSpan ShutdownDelay, TimeSpan RequestTimeout)
+    int Port, int MetricsPort, LogLevel LogLevel, string DatabaseUrl, TimeSpan ShutdownDelay, TimeSpan RequestTimeout)
 {
     /// <param name="get">Environment.GetEnvironmentVariable; tests pass a dictionary.</param>
     public static Config Read(Func<string, string?> get)
@@ -23,6 +24,7 @@ internal sealed record Config(
             Parsed(get, "PORT", ParsePort),
             Parsed(get, "METRICS_PORT", ParsePort),
             Parsed(get, "LOG_LEVEL", ParseLevel),
+            Setting(get, "DATABASE_URL"),
             Parsed(get, "SHUTDOWN_DELAY_SECS", text => TimeSpan.FromSeconds(ParseInteger(text, 0, 3600))),
             Parsed(get, "REQUEST_TIMEOUT_SECS", text => TimeSpan.FromSeconds(ParseInteger(text, 1, 3600))));
         return config.Port != config.MetricsPort
diff --git a/Service/Program.cs b/Service/Program.cs
index 695a658..7da5961 100644
--- a/Service/Program.cs
+++ b/Service/Program.cs
@@ -7,14 +7,23 @@ internal sealed partial class Program
 {
     public static async Task<int> RunAsync(string[] args)
     {
-        if (args.Length > 0)
+        var migrating = args is ["migrate"];
+        if (args.Length > 0 && !migrating)
         {
-            return Fail($"unknown arguments [{string.Join(", ", args)}]", null);
+            return Fail($"unknown arguments [{string.Join(", ", args)}]; usage: app.dll [migrate]", null);
         }
 
         try
         {
             var config = Config.Read(Environment.GetEnvironmentVariable);
+            // Closed after the app: no request is open any more.
+            await using var database = await Store.ConnectAsync(config.DatabaseUrl);
+            if (migrating)
+            {
+                await Store.MigrateAsync(database);
+                return 0;
+            }
+
             await using var app = Server.Create(config, app => Routes.Map(app, app.Lifetime.ApplicationStopping));
             using var traces = Traces.Start(
                 Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT"), app.Services.GetRequiredService<ILogger<Traces>>());
diff --git a/Service/Service.csproj b/Service/Service.csproj
index 2936cff..19936a4 100644
--- a/Service/Service.csproj
+++ b/Service/Service.csproj
@@ -14,6 +14,8 @@
   <ItemGroup>
     <!-- The other way of .NET 10 fails a request whose body is still on its way when the server stops listening. -->
     <RuntimeHostConfigurationOption Include="Microsoft.AspNetCore.UseStreamBasedJsonParsing" Value="true" />
+    <EmbeddedResource Include="migrations/*.sql" LogicalName="%(Filename)%(Extension)" />
+    <PackageReference Include="Npgsql" />
     <PackageReference Include="OpenTelemetry.Exporter.OpenTelemetryProtocol" />
     <PackageReference Include="prometheus-net.AspNetCore" />
     <InternalsVisibleTo Include="Service.Tests" />
diff --git a/Service/Store.cs b/Service/Store.cs
new file mode 100644
index 0000000..8ba65bf
--- /dev/null
+++ b/Service/Store.cs
@@ -0,0 +1,96 @@
+using System.Reflection;
+using Npgsql;
+
+namespace Service;
+
+/// <summary>PostgreSQL: a bounded pool, and the migrations.</summary>
+internal static class Store
+{
+    // The files are compiled in.
+    private static readonly Assembly Program = typeof(Store).Assembly;
+
+    /// <summary>Fails when the database does not answer, so that a version that cannot reach it never gets ready.</summary>
+    public static async Task<NpgsqlDataSource> ConnectAsync(string url)
+    {
+        var database = NpgsqlDataSource.Create(Options(url));
+        await using var connection = await database.OpenConnectionAsync();
+        return database;
+    }
+
+    /// <summary>
+    /// Applies the files of migrations/ that the database does not have yet, by name. During a canary and after a
+    /// rollback the version before runs on the new schema: a migration only adds. What nothing uses any more goes in a
+    /// later release.
+    /// </summary>
+    public static async Task MigrateAsync(NpgsqlDataSource database)
+    {
+        await using var connection = await database.OpenConnectionAsync();
+        await using var transaction = await connection.BeginTransactionAsync();
+        // One at a time; the lock ends with the transaction.
+        await ExecuteAsync(connection, "SELECT pg_advisory_xact_lock(1)");
+        await ExecuteAsync(
+            connection,
+            """
+            CREATE TABLE IF NOT EXISTS migrations
+              (name text PRIMARY KEY, applied_at timestamptz NOT NULL DEFAULT now())
+            """);
+        foreach (var file in Program.GetManifestResourceNames().Order(StringComparer.Ordinal))
+        {
+            await ApplyAsync(connection, file);
+        }
+
+        await transaction.CommitAsync();
+    }
+
+    private static async Task ApplyAsync(NpgsqlConnection connection, string file)
+    {
+        await using var insert = new NpgsqlCommand(
+            "INSERT INTO migrations (name) VALUES ($1) ON CONFLICT DO NOTHING", connection);
+        insert.Parameters.Add(new NpgsqlParameter { Value = file });
+        if (await insert.ExecuteNonQueryAsync() == 0)
+        {
+            return;
+        }
+
+        await using var stream = Program.GetManifestResourceStream(file)
+            ?? throw new InvalidOperationException($"{file} is not in the program");
+        using var text = new StreamReader(stream);
+        await ExecuteAsync(connection, await text.ReadToEndAsync());
+    }
+
+#pragma warning disable CA2100 // the texts are this program's own
+    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
+    {
+        await using var command = new NpgsqlCommand(sql, connection);
+        await command.ExecuteNonQueryAsync();
+    }
+#pragma warning restore CA2100
+
+    /// <summary>Npgsql does not take the address as the platform writes it. An error must not have it.</summary>
+    private static string Options(string url)
+    {
+        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.UserInfo.Split(':') is not [var user, var password])
+        {
+            throw new ConfigException(
+                "DATABASE_URL is not like postgresql://<user>:<password>@<host>:<port>/<database>", null);
+        }
+
+        return new NpgsqlConnectionStringBuilder
+        {
+            Host = uri.Host,
+            Port = uri.Port,
+            Database = uri.AbsolutePath.TrimStart('/'),
+            Username = Uri.UnescapeDataString(user),
+            Password = Uri.UnescapeDataString(password),
+            // Of one pod. Postgres takes 100, and a canary doubles the pods.
+            MaxPoolSize = 5,
+            // A connection is not kept for ever: the database can move behind its name.
+            ConnectionLifetime = 30 * 60,
+            ConnectionIdleLifetime = 5 * 60,
+            // A request fails rather than wait longer for a connection.
+            Timeout = 5,
+            // The image has no Kerberos, and .NET complains about that on stderr, not in JSON.
+            GssEncryptionMode = GssEncryptionMode.Disable,
+        }.ConnectionString;
+    }
+}
diff --git a/Service/migrations/0001_greetings.sql b/Service/migrations/0001_greetings.sql
new file mode 100644
index 0000000..1a09209
--- /dev/null
+++ b/Service/migrations/0001_greetings.sql
@@ -0,0 +1,5 @@
+CREATE TABLE greetings (
+    id         bigint      GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
+    name       text        NOT NULL,
+    created_at timestamptz NOT NULL DEFAULT now()
+);
diff --git a/deploy/values.yaml b/deploy/values.yaml
index d2b7a66..25881d2 100644
--- a/deploy/values.yaml
+++ b/deploy/values.yaml
@@ -1,5 +1,32 @@
 # Values of charts/app (bnidp/platform). The platform provides the image (tag and digest), the host and the
 # platform labels: they are not set here.
+database:
+  postgres: {}
+
+hooks:
+  # Before the pods of a release: a migration that fails stops it.
+  migrate:
+    when: before
+    backoffLimit: 2
+    activeDeadlineSeconds: 120
+    containers:
+      migrate:
+        args: [migrate]
+        env: &env
+          PORT:
+            value: "8080"
+          METRICS_PORT:
+            value: "9090"
+          LOG_LEVEL:
+            value: info
+          SHUTDOWN_DELAY_SECS:
+            value: "5"
+          REQUEST_TIMEOUT_SECS:
+            value: "20"
+        resources: &resources
+          cpu: 50m
+          memory: 128Mi
+
 containers:
   app:
     ports:
@@ -7,18 +34,7 @@ containers:
         port: 8080
       metrics:
         port: 9090
-    env:
-      PORT:
-        value: "8080"
-      METRICS_PORT:
-        value: "9090"
-      LOG_LEVEL:
-        value: info
-      SHUTDOWN_DELAY_SECS:
-        value: "5"
-      # With the delay above it has to fit in terminationGracePeriodSeconds, 30 unless set.
-      REQUEST_TIMEOUT_SECS:
-        value: "20"
+    env: *env
     healthChecks:
       liveness:
         httpGet:
@@ -31,9 +47,7 @@ containers:
           port: http
         periodSeconds: 5
     # Memory is requested and the limit. CPU has no limit.
-    resources:
-      cpu: 50m
-      memory: 128Mi
+    resources: *resources
     securityContext:
       runAsNonRoot: true
       readOnlyRootFilesystem: true
diff --git a/licenses/npgsql.txt b/licenses/npgsql.txt
new file mode 100644
index 0000000..c551cb7
--- /dev/null
+++ b/licenses/npgsql.txt
@@ -0,0 +1,17 @@
+Copyright (c) 2002-2025, Npgsql
+
+Permission to use, copy, modify, and distribute this software and its
+documentation for any purpose, without fee, and without a written agreement
+is hereby granted, provided that the above copyright notice and this
+paragraph and the following two paragraphs appear in all copies.
+
+IN NO EVENT SHALL NPGSQL BE LIABLE TO ANY PARTY FOR DIRECT, INDIRECT,
+SPECIAL, INCIDENTAL, OR CONSEQUENTIAL DAMAGES, INCLUDING LOST PROFITS,
+ARISING OUT OF THE USE OF THIS SOFTWARE AND ITS DOCUMENTATION, EVEN IF
+Npgsql HAS BEEN ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
+
+NPGSQL SPECIFICALLY DISCLAIMS ANY WARRANTIES, INCLUDING, BUT NOT LIMITED
+TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR
+PURPOSE. THE SOFTWARE PROVIDED HEREUNDER IS ON AN "AS IS" BASIS, AND Npgsql
+HAS NO OBLIGATIONS TO PROVIDE MAINTENANCE, SUPPORT, UPDATES, ENHANCEMENTS,
+OR MODIFICATIONS.
```
