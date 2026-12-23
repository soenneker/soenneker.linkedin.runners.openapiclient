using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.File.Abstract;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.OpenApi;
using Microsoft.OpenApi.Reader;

namespace Soenneker.LinkedIn.Runners.OpenApiClient.Documentation;

public sealed class DocumentationSpecGenerator(ILearnDocumentationSource source, IPostmanSpecSource postmanSource, ILogger<DocumentationSpecGenerator> logger,
    IFileUtil fileUtil, IDirectoryUtil directoryUtil) : IDocumentationSpecGenerator
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public async Task<bool> Generate(string outputDirectory, DocumentationOptions options, CancellationToken cancellationToken = default)
    {
        options.Validate();
        string specPath = Path.Combine(outputDirectory, "openapi.json");
        string snapshotDirectory = Path.Combine(outputDirectory, "documentation");
        string manifestPath = Path.Combine(snapshotDirectory, "manifest.json");
        string baseline = options.BaselineDirectory != null && await fileUtil.Exists(Path.Combine(options.BaselineDirectory, "documentation", "manifest.json"), cancellationToken)
            ? options.BaselineDirectory : outputDirectory;
        string baselineManifest = Path.Combine(baseline, "documentation", "manifest.json");
        string baselineSpec = Path.Combine(baseline, "openapi.json");
        JsonObject? previousManifest = await fileUtil.Exists(baselineManifest, cancellationToken) ? JsonNode.Parse(await fileUtil.Read(baselineManifest, cancellationToken: cancellationToken))!.AsObject() : null;
        JsonObject? previousSpec = await fileUtil.Exists(baselineSpec, cancellationToken) ? JsonNode.Parse(await fileUtil.Read(baselineSpec, cancellationToken: cancellationToken))!.AsObject() : null;
        JsonObject? publishedSpec = baselineSpec == specPath ? previousSpec : await fileUtil.Exists(specPath, cancellationToken) ? JsonNode.Parse(await fileUtil.Read(specPath, cancellationToken: cancellationToken))!.AsObject() : null;
        IReadOnlyList<DocumentationPage> pages;
        PostmanBuild postman;
        string[] missingPages;
        try
        {
            postman = await postmanSource.Read(outputDirectory, options, cancellationToken);
            pages = await source.Read(options, cancellationToken);
            missingPages = previousManifest?.Select(p => p.Key).Except(pages.Select(p => p.Url), StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray() ?? [];
            if (missingPages.Length > 0)
            {
                var retainedPages = pages.ToList();
                foreach (string url in missingPages)
                {
                    string name = Hash(url)[..24] + ".json";
                    string path = Path.Combine(baseline, "documentation", name);
                    if (!await fileUtil.Exists(path, cancellationToken))
                        throw new InvalidOperationException("No saved documentation snapshot is available for " + url);
                    string content = await fileUtil.Read(path, cancellationToken: cancellationToken);
                    string? expectedHash = previousManifest![url]?["sha256"]?.GetValue<string>();
                    // Git checkouts may convert JSON line endings on Windows.
                    if (Hash(content) != expectedHash && Hash(content.Replace("\r\n", "\n", StringComparison.Ordinal)) != expectedHash)
                        throw new InvalidOperationException("Saved documentation snapshot checksum does not match for " + url);
                    DocumentationPage? retained = JsonSerializer.Deserialize(content, AotJsonContext.Get<DocumentationPage>(JsonOptions));
                    if (retained == null || retained.Url != url)
                        throw new InvalidOperationException("Cannot retain the saved documentation snapshot for " + url);
                    retainedPages.Add(retained);
                    logger.LogWarning("Previously tracked documentation disappeared from the crawl: {Url}. Retaining its saved snapshot and continuing the update.", url);
                }
                pages = retainedPages.OrderBy(p => p.Url, StringComparer.Ordinal).ToArray();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await directoryUtil.Create(snapshotDirectory, cancellationToken: cancellationToken);
            await WriteIfChanged(Path.Combine(snapshotDirectory, "crawl-failure.json"), JsonSerializer.Serialize(new CrawlFailureReport {
                Error = ex.Message,
                PreviousSpecificationRetained = true
            }, AotJsonContext.Get<CrawlFailureReport>(JsonOptions)) + "\n", cancellationToken);
            throw;
        }
        var manifest = new JsonObject();
        var snapshots = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (DocumentationPage page in pages)
        {
            string content = JsonSerializer.Serialize(page, AotJsonContext.Get<DocumentationPage>(JsonOptions)) + "\n";
            string name = Hash(page.Url)[..24] + ".json";
            snapshots[name] = content;
            manifest[page.Url] = new JsonObject { ["file"] = name, ["sha256"] = Hash(content), ["version"] = page.Version, ["error"] = page.Error };
        }
        string[] unreadablePreviousPages = pages.Where(p => p.Error != null && previousManifest?.ContainsKey(p.Url) == true && previousManifest[p.Url]?["error"] == null).Select(p => p.Url).ToArray();
        if (unreadablePreviousPages.Length > 0)
        {
            await directoryUtil.Create(snapshotDirectory, cancellationToken: cancellationToken);
            await WriteIfChanged(Path.Combine(snapshotDirectory, "crawl-failure.json"), JsonSerializer.Serialize(new UnreadablePagesReport {
                UnreadablePreviouslyTrackedPages = unreadablePreviousPages,
                PreviousSpecificationRetained = true
            }, AotJsonContext.Get<UnreadablePagesReport>(JsonOptions)) + "\n", cancellationToken);
            throw new InvalidOperationException("Previously readable documentation could not be fetched. The previous specification was retained: " + string.Join(", ", unreadablePreviousPages));
        }
        var postmanManifest = new JsonObject();
        string previousPostmanPath = Path.Combine(baseline, "documentation", "postman-manifest.json");
        JsonObject? previousPostman = await fileUtil.Exists(previousPostmanPath, cancellationToken) ? JsonNode.Parse(await fileUtil.Read(previousPostmanPath, cancellationToken: cancellationToken))!.AsObject() : null;
        foreach ((string name, string raw) in postman.Collections)
        {
            string filename = "postman-" + name + ".json";
            string content = Serialize(JsonNode.Parse(raw)!);
            snapshots[filename] = content;
            postmanManifest[name] = new JsonObject
            {
                ["file"] = filename,
                ["sha256"] = Hash(content),
                ["fetchIssue"] = postman.Issues?.FirstOrDefault(i => i.Section == name)?.Message
            };
        }
        string[] changedCollections = postmanManifest.Where(p => !JsonNode.DeepEquals(previousPostman?[p.Key], p.Value)).Select(p => p.Key)
            .Union(previousPostman?.Select(p => p.Key).Except(postmanManifest.Select(p => p.Key)) ?? []).Order(StringComparer.Ordinal).ToArray();
        DocumentationBuild build = new HybridOpenApiBuilder().Build(postman.Document, new DocumentationOpenApiBuilder().Build(pages));
        if (postman.Issues is { Count: > 0 })
        {
            build = build with { Issues = build.Issues.Concat(postman.Issues).ToArray() };
            foreach (DocumentationIssue issue in postman.Issues) logger.LogWarning("{Collection}: {Message}", issue.Section, issue.Message);
        }
        string serialized = Serialize(build.Document);
        using (var stream = new StringStream(serialized, Encoding.UTF8))
        {
            ReadResult parsed = await new OpenApiJsonReader().ReadAsync(stream, new Uri(Path.GetFullPath(specPath)), new OpenApiReaderSettings(), cancellationToken);
            string[] errors = (parsed.Diagnostic?.Errors.Select(e => e.Message) ?? [])
                .Concat(parsed.Document?.Validate(ValidationRuleSet.GetDefaultRuleSet()).Select(e => e.Message) ?? []).Distinct().ToArray();
            if (parsed.Document == null || errors.Length > 0)
            {
                await directoryUtil.Create(snapshotDirectory, cancellationToken: cancellationToken);
                await WriteIfChanged(Path.Combine(snapshotDirectory, "crawl-failure.json"), JsonSerializer.Serialize(new ValidationErrorsReport { ValidationErrors = errors, PreviousSpecificationRetained = true }, AotJsonContext.Get<ValidationErrorsReport>(JsonOptions)) + "\n", cancellationToken);
                throw new InvalidOperationException("Generated OpenAPI failed validation: " + string.Join("; ", errors));
            }
        }
        bool changed = publishedSpec == null || !JsonNode.DeepEquals(publishedSpec, build.Document);
        bool baselineChanged = ReferenceEquals(previousSpec, publishedSpec) ? changed : previousSpec == null || !JsonNode.DeepEquals(previousSpec, build.Document);
        string[] changedPages = manifest.Where(p => !JsonNode.DeepEquals(previousManifest?[p.Key], p.Value)).Select(p => p.Key).Order(StringComparer.Ordinal).ToArray();
        string[] removedOperations = previousSpec?["x-generator"]?.ToString() == "linkedin-postman-learn-v1"
            ? Operations(previousSpec).Except(Operations(build.Document), StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray() : [];
        if (removedOperations.Length > 0)
        {
            await directoryUtil.Create(snapshotDirectory, cancellationToken: cancellationToken);
            await WriteIfChanged(Path.Combine(snapshotDirectory, "crawl-failure.json"), JsonSerializer.Serialize(new RemovedOperationsReport { RemovedOperations = removedOperations, PreviousSpecificationRetained = true }, AotJsonContext.Get<RemovedOperationsReport>(JsonOptions)) + "\n", cancellationToken);
            throw new InvalidOperationException("Previously generated operations disappeared from the documentation. Review these removals before replacing the baseline: " + string.Join(", ", removedOperations));
        }
        await directoryUtil.Create(snapshotDirectory, cancellationToken: cancellationToken);
        string failurePath = Path.Combine(snapshotDirectory, "crawl-failure.json");
        await fileUtil.DeleteIfExists(failurePath, cancellationToken: cancellationToken);
        foreach ((string name, string content) in snapshots)
            await WriteIfChanged(Path.Combine(snapshotDirectory, name), content, cancellationToken);
        await WriteIfChanged(manifestPath, Serialize(manifest), cancellationToken);
        await WriteIfChanged(Path.Combine(snapshotDirectory, "postman-manifest.json"), Serialize(postmanManifest), cancellationToken);
        await WriteIfChanged(Path.Combine(snapshotDirectory, "coverage.json"), JsonSerializer.Serialize(new CoverageReport {
            Pages = pages.Count,
            RetainedMissingPages = missingPages,
            PostmanCollections = postman.Collections.Count,
            PostmanFetchIssues = postman.Issues,
            ResponsesEnrichedFromLearn = build.Document["paths"]!.AsObject().SelectMany(p => p.Value!.AsObject())
                .Where(p => p.Value is JsonObject).SelectMany(p => (p.Value?["responses"] as JsonObject)?.Select(r => r.Value) ?? [])
                .Count(r => (r?["content"] as JsonObject)?.Any(m => m.Value?["x-linkedin-learn-schema"]?.ToString() == "true") == true),
            Operations = Operations(build.Document).Count(),
            Schemas = build.Document["components"]!["schemas"]!.AsObject().Count,
            Issues = build.Issues
        }, AotJsonContext.Get<CoverageReport>(JsonOptions)) + "\n", cancellationToken);
        // Keep the last meaningful change report on no-op runs to avoid an extra commit the next day.
        if (changedPages.Length > 0 || changedCollections.Length > 0 || baselineChanged)
            await WriteIfChanged(Path.Combine(snapshotDirectory, "changes.json"), JsonSerializer.Serialize(new ChangesReport {
                ChangedPages = changedPages,
                ChangedPostmanCollections = changedCollections,
                PostmanFetchIssues = postman.Issues,
                AddedOperations = Operations(build.Document).Except(previousSpec == null ? [] : Operations(previousSpec), StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
                RemovedOperations = removedOperations,
                SpecificationChanges = Differences(previousSpec, build.Document, "").ToArray(),
                SpecificationChanged = baselineChanged
            }, AotJsonContext.Get<ChangesReport>(JsonOptions)) + "\n", cancellationToken);
        await WriteIfChanged(specPath, serialized, cancellationToken);
        logger.LogInformation("LinkedIn documentation: {Pages} pages, {Operations} operations, {Issues} unresolved definitions; spec changed: {Changed}", pages.Count, Operations(build.Document).Count(), build.Issues.Count, changed);
        if (!options.SpecOnly && options.FailOnUnresolvedSchemas && build.Issues.Count > 0)
            throw new DocumentationReviewRequiredException($"Documentation conversion has {build.Issues.Count} unresolved definitions. Inspect documentation/coverage.json; publication was stopped. Set Documentation:FailOnUnresolvedSchemas=false only after reviewing the reported gaps.");
        return changed;
    }

    private static IEnumerable<string> Operations(JsonObject document) => document["paths"]?.AsObject()
        .SelectMany(p => p.Value!.AsObject().Where(o => o.Key is "get" or "post" or "put" or "patch" or "delete" or "head" or "options").Select(o => o.Key.ToUpperInvariant() + " " + p.Key)) ?? [];

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static IEnumerable<SpecificationDifference> Differences(JsonNode? before, JsonNode? after, string pointer)
    {
        if (JsonNode.DeepEquals(before, after)) yield break;
        if (before is JsonObject left && after is JsonObject right)
        {
            foreach (string key in left.Select(p => p.Key).Union(right.Select(p => p.Key)).Order(StringComparer.Ordinal))
                foreach (SpecificationDifference difference in Differences(left[key], right[key], pointer + "/" + key.Replace("~", "~0").Replace("/", "~1")))
                    yield return difference;
        }
        else yield return new SpecificationDifference(pointer, before?.DeepClone(), after?.DeepClone());
    }

    private static string Serialize(JsonNode node)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
            WriteSorted(writer, node);

        buffer.GetSpan(1)[0] = (byte)'\n';
        buffer.Advance(1);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteSorted(Utf8JsonWriter writer, JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            writer.WriteStartObject();
            KeyValuePair<string, JsonNode?>[] members = ArrayPool<KeyValuePair<string, JsonNode?>>.Shared.Rent(obj.Count);
            try
            {
                Span<KeyValuePair<string, JsonNode?>> entries = members.AsSpan(0, obj.Count);
                for (int i = 0; i < entries.Length; i++)
                    entries[i] = obj.GetAt(i);
                entries.Sort(static (left, right) => string.CompareOrdinal(left.Key, right.Key));
                foreach (var member in entries)
                {
                    writer.WritePropertyName(member.Key);
                    WriteSorted(writer, member.Value);
                }
            }
            finally
            {
                Array.Clear(members, 0, obj.Count);
                ArrayPool<KeyValuePair<string, JsonNode?>>.Shared.Return(members);
            }
            writer.WriteEndObject();
        }
        else if (node is JsonArray array)
        {
            writer.WriteStartArray();
            foreach (JsonNode? child in array)
                WriteSorted(writer, child);
            writer.WriteEndArray();
        }
        else if (node == null) writer.WriteNullValue();
        else node.WriteTo(writer, JsonOptions);
    }

    private async Task WriteIfChanged(string path, string content, CancellationToken cancellationToken)
    {
        if (await fileUtil.Exists(path, cancellationToken) && await fileUtil.Read(path, cancellationToken: cancellationToken) == content) return;
        await fileUtil.WriteAtomically(path, content, cancellationToken: cancellationToken);
    }
}
