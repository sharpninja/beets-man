using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace BeetsMan.Host.Testing;

/// <summary>Checks the approved optical publication semantics independently of exact model and inventory equality.</summary>
/// <remarks>2026-12-13: TR-MEDIAWORKFLOW-ARCH-001#ac-contract, FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc and TR-RECORDS-ARCH-001#ac-litedb-c4-entities and TEST-RECORDS-002 preserve platform-specific transfer meaning without a BSON shape change.</remarks>
internal static class LiteDbMediaJobPublicationSemantics
{
    internal static void VerifyDescription(string text, string artifact)
    {
        Require("Linux Path is a logical reservation locator", "Linux logical reservation");
        Require("anonymous same-volume file", "Linux anonymous same-volume file");
        Require("first link from the verified descriptor", "Linux first link from its verified descriptor");
        Require("Windows Path names the actual same-volume temporary file", "Windows actual same-volume path");
        Require("renames the verified held handle", "Windows held-handle rename");
        Require("Legacy named transfers retain their actual scoped temporary path", "legacy named transfer");
        Require("Path and BirthIdentity before publication", "exact Path and BirthIdentity checkpoint");
        Require("Older rows omit the optional transfer", "older optional transfer omission");

        void Require(string clause, string expectation) =>
            Assert.True(text.Contains(clause, StringComparison.Ordinal), $"{artifact} must preserve {expectation}.");
    }

    internal static string ReadRenderedMediaJobDescription(string svg)
    {
        var image = XDocument.Parse(svg);
        var labels = image.Descendants()
            .Where(node => string.Equals(node.Name.LocalName, "g", StringComparison.Ordinal) &&
                string.Equals(node.Attribute("class")?.Value, "entity", StringComparison.Ordinal))
            .Select(group => Normalize(string.Join(" ", group.Descendants()
                .Where(node => string.Equals(node.Name.LocalName, "text", StringComparison.Ordinal))
                .Select(node => node.Value))));
        return Assert.Single(labels, label => label.StartsWith("Desktop / media_jobs ", StringComparison.Ordinal));
    }

    private static string Normalize(string value) => Regex.Replace(value, @"\s+", " ").Trim();
}
