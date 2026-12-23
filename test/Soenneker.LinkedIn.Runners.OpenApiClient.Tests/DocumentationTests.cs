using Soenneker.Utils.Path;
using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.MemoryStream;
using Soenneker.Utils.File.Abstract;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.OpenApi.Reader;
using Soenneker.LinkedIn.Runners.OpenApiClient.Documentation;

namespace Soenneker.LinkedIn.Runners.OpenApiClient.Tests;

public sealed class DocumentationTests
{
    private static readonly IDirectoryUtil _directories = new Soenneker.Utils.Directory.DirectoryUtil(new PathUtil(), NullLogger<Soenneker.Utils.Directory.DirectoryUtil>.Instance);

    private static readonly IFileUtil _files = new Soenneker.Utils.File.FileUtil(NullLogger<Soenneker.Utils.File.FileUtil>.Instance, new MemoryStreamUtil());

    [Test]
    public void DuplicateExamplePropertiesAreNormalizedBeforeSchemaInference()
    {
        const string example = """
            {
                "downloadUrlExpiresAt": "obsolete",
                "downloadUrlExpiresAt": 123,
                "nested": { "active": 0, "active": true },
                "elements": [{ "name": 42, "name": "widget" }],
                "empty": "obsolete", "empty": null,
                "Name": "case-sensitive"
            }
            """;
        DocumentationPage page = Page();
        page.Blocks =
        [
            new() { Kind = "code", Section = "Get", Text = "GET https://api.linkedin.com/rest/widgets" },
            new() { Kind = "code", Section = "Response", Text = example }
        ];
        JsonObject document = new DocumentationOpenApiBuilder().Build([page]).Document;
        JsonNode properties = document["paths"]!["/rest/widgets"]!["get"]!["responses"]!["default"]!["content"]!["application/json"]!["schema"]!["properties"]!;
        Check(properties["downloadUrlExpiresAt"]!["type"]!.ToString() == "integer", "Duplicate scalar inferred incorrectly.");
        Check(properties["empty"] != null && properties["empty"]!["type"] == null && properties["Name"] != null, "Null or case-sensitive property was lost.");
        Check(properties["nested"]!["properties"]!["active"]!["type"]!.ToString() == "boolean", "Nested duplicate inferred incorrectly.");
        Check(properties["elements"]!["items"]!["properties"]!["name"]!["type"]!.ToString() == "string", "Array duplicate inferred incorrectly.");
        Check(document.ToJsonString().Length > 0, "Generated document could not be serialized.");
    }

    [Test]
    public async ValueTask ConvertsGenericTablesAndSeparatesCreateRequirementsFromResponses(CancellationToken cancellationToken)
    {
        DocumentationBuild result = new DocumentationOpenApiBuilder().Build([Page()]);
        JsonNode request = result.Document["paths"]!["/rest/widgets"]!["post"]!["requestBody"]!["content"]!["application/json"]!["schema"]!;
        JsonNode response = result.Document["paths"]!["/rest/widgets/{widgetsId}"]!["get"]!["responses"]!["default"]!["content"]!["application/json"]!["schema"]!;
        Check(request["properties"]!["id"]!["readOnly"]!.GetValue<bool>(), "Read-only field was lost.");
        Check(request["required"]!.AsArray().Any(v => v!.ToString() == "owner"), "Create-only requirement was lost.");
        Check(!response["required"]!.AsArray().Any(v => v!.ToString() == "owner"), "Create-only requirement leaked into response.");
        Check(request["properties"]!["state"]!["enum"]!.AsArray().Count == 2, "Documented enum values were lost.");
        Check(!request["required"]!.AsArray().Any(v => v!.ToString() == "note"), "An example-only field was made required.");
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(result.Document.ToJsonString()));
        var read = await new OpenApiJsonReader().ReadAsync(stream, new Uri("https://example.test/openapi.json"), new OpenApiReaderSettings(), cancellationToken: cancellationToken);
        Check(read.Document != null && read.Diagnostic?.Errors.Any() != true, "Generated OpenAPI did not parse: " + string.Join("; ", read.Diagnostic?.Errors.Select(e => e.Message) ?? []));
    }

    [Test]
    public void QueryTunnelingAndBatchResponseMapsDoNotCreateFakeEndpointsOrProperties()
    {
        DocumentationPage page = Page();
        page.Blocks =
        [
            new() { Kind = "code", Section = "Get", Text = "curl -X POST 'https://api.linkedin.com/rest/widgets/{encoded Widget URN}' -H 'X-HTTP-Method-Override: GET'" },
            new() { Kind = "code", Section = "Response", Text = "{\"results\":{\"urn:li:widget:123\":{\"id\":\"abc\",\"state\":\"ACTIVE\"}}}" }
        ];
        JsonObject paths = new DocumentationOpenApiBuilder().Build([page]).Document["paths"]!.AsObject();
        Check(paths.Count == 1 && paths["/rest/widgets/{widgetsId}"]?["get"] != null, "Query tunneling created the wrong method or route.");
        JsonNode results = paths["/rest/widgets/{widgetsId}"]!["get"]!["responses"]!["default"]!["content"]!["application/json"]!["schema"]!["properties"]!["results"]!;
        Check(results["additionalProperties"] != null && results["properties"] == null, "A sample URN was emitted as a model property.");
    }

    [Test]
    public async ValueTask DailyRunsAreStableAndReportFieldChanges(CancellationToken cancellationToken)
    {
        string directory = Path.Combine(Path.GetTempPath(), "linkedin-docs-test-" + Guid.NewGuid().ToString("N"));
        await _directories.Create(directory, cancellationToken: cancellationToken);
        try
        {
            var source = new FakeSource { Pages = [Page()] };
            var generator = new DocumentationSpecGenerator(source, new FakePostmanSource(), NullLogger<DocumentationSpecGenerator>.Instance, _files, _directories);
            var options = new DocumentationOptions { SpecOnly = true };
            Check(await generator.Generate(directory, options, cancellationToken: cancellationToken), "First generation was not detected.");
            string original = await _files.Read(Path.Combine(directory, "openapi.json"), cancellationToken: cancellationToken);
            string report = await _files.Read(Path.Combine(directory, "documentation", "changes.json"), cancellationToken: cancellationToken);
            Check(!await generator.Generate(directory, options, cancellationToken: cancellationToken), "Identical documentation generated a change.");
            Check(report == await _files.Read(Path.Combine(directory, "documentation", "changes.json"), cancellationToken: cancellationToken), "No-op run churned the change report.");
            source.Pages[0].Blocks[0].Rows.Add([new() { Text = "newField" }, new() { Text = "boolean" }, new() { Text = "Added by documentation" }, new() { Text = "optional" }]);
            Check(await generator.Generate(directory, options, cancellationToken: cancellationToken), "New documented field was not detected without a code change.");
            string updated = await _files.Read(Path.Combine(directory, "openapi.json"), cancellationToken: cancellationToken);
            Check(original != updated && updated.Contains("newField", StringComparison.Ordinal), "New field missing from spec.");
            Check((await _files.Read(Path.Combine(directory, "documentation", "changes.json"), cancellationToken: cancellationToken)).Contains("newField", StringComparison.Ordinal), "Field change missing from report.");
            source.Failure = new InvalidOperationException("HTTP 503");
            await MustFail(() => generator.Generate(directory, options, cancellationToken: cancellationToken));
            Check(updated == await _files.Read(Path.Combine(directory, "openapi.json"), cancellationToken: cancellationToken), "Failed crawl replaced the last good spec.");
            source.Failure = null;
            source.Pages[0].Error = "HTTP 503";
            source.Pages[0].Blocks.Clear();
            await MustFail(() => generator.Generate(directory, options, cancellationToken: cancellationToken));
            Check(updated == await _files.Read(Path.Combine(directory, "openapi.json"), cancellationToken: cancellationToken), "An unreadable tracked article replaced the last good spec.");
        }
        finally { await _directories.Delete(directory); }
    }

    [Test]
    public async ValueTask MissingPreviouslyTrackedPagesRetainSnapshotsAndAllowUpdates(CancellationToken cancellationToken)
    {
        string directory = Path.Combine(Path.GetTempPath(), "linkedin-docs-test-" + Guid.NewGuid().ToString("N"));
        await _directories.Create(directory, cancellationToken: cancellationToken);
        try
        {
            var missing = new DocumentationPage { Url = "https://learn.microsoft.com/en-us/linkedin/shared/extra", Title = "Extra",
                Blocks = [new() { Kind = "code", Section = "Get", Text = "GET https://api.linkedin.com/rest/extra" }] };
            var source = new FakeSource { Pages = [Page(), missing] };
            var generator = new DocumentationSpecGenerator(source, new FakePostmanSource { Pages = [Page(), missing] }, NullLogger<DocumentationSpecGenerator>.Instance, _files, _directories);
            var options = new DocumentationOptions { SpecOnly = true };
            await generator.Generate(directory, options, cancellationToken: cancellationToken);
            string previous = await _files.Read(Path.Combine(directory, "openapi.json"), cancellationToken: cancellationToken);
            source.Pages.RemoveAt(1);
            Check(!await generator.Generate(directory, options, cancellationToken: cancellationToken), "Retained snapshot changed the specification.");
            Check(previous == await _files.Read(Path.Combine(directory, "openapi.json"), cancellationToken: cancellationToken), "Missing article changed the spec.");
            JsonNode coverage = JsonNode.Parse(await _files.Read(Path.Combine(directory, "documentation", "coverage.json"), cancellationToken: cancellationToken))!;
            Check(coverage["RetainedMissingPages"]![0]!.ToString() == missing.Url, "Missing page retention was not reported.");
            source.Pages[0].Blocks[0].Rows.Add([new() { Text = "newField" }, new() { Text = "boolean" }, new() { Text = "New field" }, new() { Text = "optional" }]);
            string client = Path.Combine(directory, "client");
            Check(await generator.Generate(client, new DocumentationOptions { SpecOnly = true, BaselineDirectory = directory }, cancellationToken: cancellationToken), "Missing page prevented other updates.");
            string updated = await _files.Read(Path.Combine(client, "openapi.json"), cancellationToken: cancellationToken);
            Check(updated.Contains("newField", StringComparison.Ordinal) && updated.Contains("/rest/extra", StringComparison.Ordinal), "Updated or retained definitions were lost.");
            Check(!await generator.Generate(client, options, cancellationToken: cancellationToken), "Retained snapshot was not copied to the output directory.");
            source.Pages.Add(missing);
            Check(!await generator.Generate(client, options, cancellationToken: cancellationToken), "Returning page changed the specification.");
            coverage = JsonNode.Parse(await _files.Read(Path.Combine(client, "documentation", "coverage.json"), cancellationToken: cancellationToken))!;
            Check(coverage["RetainedMissingPages"]!.AsArray().Count == 0, "Returning page was still reported as missing.");
        }
        finally { await _directories.Delete(directory); }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async ValueTask UnusableMissingPageSnapshotsPreservePublishedSpecification(bool corrupt, CancellationToken cancellationToken)
    {
        string directory = Path.Combine(Path.GetTempPath(), "linkedin-docs-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var source = new FakeSource { Pages = [Page()] };
            var generator = new DocumentationSpecGenerator(source, new FakePostmanSource(), NullLogger<DocumentationSpecGenerator>.Instance, _files, _directories);
            var options = new DocumentationOptions { SpecOnly = true };
            await generator.Generate(directory, options, cancellationToken: cancellationToken);
            string previous = await _files.Read(Path.Combine(directory, "openapi.json"), cancellationToken: cancellationToken);
            string manifestPath = Path.Combine(directory, "documentation", "manifest.json");
            string manifest = await _files.Read(manifestPath, cancellationToken: cancellationToken);
            string snapshot = Path.Combine(directory, "documentation", JsonNode.Parse(manifest)![source.Pages[0].Url]!["file"]!.GetValue<string>());
            if (corrupt)
                await _files.Write(snapshot, (await _files.Read(snapshot, cancellationToken: cancellationToken)).Replace("Widgets", "Corrupted", StringComparison.Ordinal), cancellationToken: cancellationToken);
            else
                await _files.Delete(snapshot, cancellationToken: cancellationToken);
            source.Pages.Clear();
            await MustFail(() => generator.Generate(directory, options, cancellationToken: cancellationToken));
            Check(previous == await _files.Read(Path.Combine(directory, "openapi.json"), cancellationToken: cancellationToken), "Unusable snapshot replaced the published specification.");
            Check(manifest == await _files.Read(manifestPath, cancellationToken: cancellationToken), "Unusable snapshot replaced the manifest.");
            JsonNode failure = JsonNode.Parse(await _files.Read(Path.Combine(directory, "documentation", "crawl-failure.json"), cancellationToken: cancellationToken))!;
            Check(failure["PreviousSpecificationRetained"]!.GetValue<bool>() && failure["Error"]!.ToString().Contains(Page().Url, StringComparison.Ordinal), "Snapshot failure was not reported.");
        }
        finally { if (await _directories.Exists(directory)) await _directories.Delete(directory); }
    }

    [Test]
    public async ValueTask CachedDraftStillRequiresClientGenerationWhenNotPublished(CancellationToken cancellationToken)
    {
        string directory = Path.Combine(Path.GetTempPath(), "linkedin-docs-test-" + Guid.NewGuid().ToString("N"));
        await _directories.Create(directory, cancellationToken: cancellationToken);
        try
        {
            var generator = new DocumentationSpecGenerator(new FakeSource { Pages = [Page()] }, new FakePostmanSource(), NullLogger<DocumentationSpecGenerator>.Instance, _files, _directories);
            string baseline = Path.Combine(directory, "baseline");
            await generator.Generate(baseline, new DocumentationOptions { SpecOnly = true }, cancellationToken: cancellationToken);
            bool changed = await generator.Generate(Path.Combine(directory, "client"), new DocumentationOptions { SpecOnly = true, BaselineDirectory = baseline }, cancellationToken: cancellationToken);
            Check(changed, "An unpublished cached draft incorrectly skipped client generation.");
        }
        finally { await _directories.Delete(directory); }
    }

    [Test]
    public void DocumentationUrlsStayOfficialAndVersioned()
    {
        Check(DocumentationUrl.Normalize("https://example.org/en-us/linkedin/api") == null, "External URL accepted.");
        Check(DocumentationUrl.Normalize("https://docs.microsoft.com/linkedin/shared/api#field") == "https://learn.microsoft.com/en-us/linkedin/shared/api", "Legacy official documentation link was lost.");
        Check(DocumentationUrl.Normalize("https://learn.microsoft.com/en-us/azure/api") == null, "Unrelated Learn product accepted.");
        Check(DocumentationUrl.Normalize("https://learn.microsoft.com/en-us/linkedin/marketing/api?view=old#field", "202609") == "https://learn.microsoft.com/en-us/linkedin/marketing/api?view=li-lms-2026-09&preserve-view=true", "Version not pinned consistently.");
    }

    private static DocumentationPage Page() => new()
    {
        Url = "https://learn.microsoft.com/en-us/linkedin/shared/widgets",
        Title = "Widgets",
        Blocks =
        [
            new() { Kind = "table", Section = "Widget Schema", Anchor = "widget", Headers = ["Field", "Type", "Description", "Required"], Rows =
            [
                [new() { Text = "id" }, new() { Text = "string" }, new() { Text = "Identifier" }, new() { Text = "read-only" }],
                [new() { Text = "owner" }, new() { Text = "URN" }, new() { Text = "Owner" }, new() { Text = "create-only required" }],
                [new() { Text = "state" }, new() { Text = "enum", Values = ["ACTIVE - Active widget", "ARCHIVED - Archived widget"] }, new() { Text = "State" }, new() { Text = "required" }]
            ] },
            new() { Kind = "code", Section = "Create", Anchor = "create", Text = "POST https://api.linkedin.com/rest/widgets\n{\"owner\":\"urn:li:person:1\",\"state\":\"ACTIVE\",\"note\":\"example\"}" },
            new() { Kind = "text", Section = "Create", Text = "201 response with x-restli-id." },
            new() { Kind = "code", Section = "Get", Anchor = "get", Text = "GET https://api.linkedin.com/rest/widgets/{widget id}" },
            new() { Kind = "code", Section = "Response", Text = "{\"id\":\"abc\",\"owner\":\"urn:li:person:1\",\"state\":\"ACTIVE\"}" }
        ]
    };

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task MustFail(Func<Task<bool>> action)
    {
        try { await action(); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("Expected incomplete documentation to be rejected.");
    }

    [Test]
    public async ValueTask CollectionChangesAndFetchFailuresAreTrackedWithoutDiscardingTheSpecification(CancellationToken cancellationToken)
    {
        string directory = Path.Combine(Path.GetTempPath(), "linkedin-hybrid-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var postman = new FakePostmanSource();
            postman.Collections["widgets"] = "{\"info\":{\"name\":\"Widgets\"},\"item\":[]}";
            var generator = new DocumentationSpecGenerator(new FakeSource { Pages = [Page()] }, postman, NullLogger<DocumentationSpecGenerator>.Instance, _files, _directories);
            var options = new DocumentationOptions { SpecOnly = true };
            await generator.Generate(directory, options, cancellationToken: cancellationToken);
            Check(!await generator.Generate(directory, options, cancellationToken: cancellationToken), "Identical hybrid sources were unstable.");
            postman.Collections["widgets"] = "{\"info\":{\"name\":\"Updated widgets\"},\"item\":[]}";
            Check(!await generator.Generate(directory, options, cancellationToken: cancellationToken), "Raw metadata-only change regenerated the client.");
            JsonNode changes = JsonNode.Parse(await _files.Read(Path.Combine(directory, "documentation", "changes.json"), cancellationToken: cancellationToken))!;
            Check(changes["ChangedPostmanCollections"]![0]!.ToString() == "widgets", "Collection change was not reported.");
            string previous = await _files.Read(Path.Combine(directory, "openapi.json"), cancellationToken: cancellationToken);
            postman.Failure = new InvalidOperationException("Source unavailable with no previous snapshot");
            await MustFail(() => generator.Generate(directory, options, cancellationToken: cancellationToken));
            Check(previous == await _files.Read(Path.Combine(directory, "openapi.json"), cancellationToken: cancellationToken), "Download failure replaced the spec.");
        }
        finally { if (await _directories.Exists(directory)) await _directories.Delete(directory); }
    }

    private sealed class FakePostmanSource : IPostmanSpecSource
    {
        public List<DocumentationPage> Pages { get; set; } = [Page()];
        public Dictionary<string, string> Collections { get; } = [];
        public Exception? Failure { get; set; }
        public Task<PostmanBuild> Read(string outputDirectory, DocumentationOptions options, CancellationToken cancellationToken = default) => Failure != null
            ? Task.FromException<PostmanBuild>(Failure)
            : Task.FromResult(new PostmanBuild(new DocumentationOpenApiBuilder().Build(Pages).Document, Collections));
    }

    private sealed class FakeSource : ILearnDocumentationSource
    {
        public List<DocumentationPage> Pages { get; set; } = [];
        public Exception? Failure { get; set; }
        public Task<IReadOnlyList<DocumentationPage>> Read(DocumentationOptions options, CancellationToken cancellationToken = default) =>
            Failure != null ? Task.FromException<IReadOnlyList<DocumentationPage>>(Failure) : Task.FromResult<IReadOnlyList<DocumentationPage>>(Pages);
    }
}
