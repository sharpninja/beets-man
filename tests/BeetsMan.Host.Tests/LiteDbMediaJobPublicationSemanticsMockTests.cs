using System.Xml.Linq;
using Xunit;
using Xunit.Sdk;
using static BeetsMan.Host.Testing.LiteDbMediaJobPublicationSemantics;

namespace BeetsMan.Host.Tests;

/// <summary>Exercises independently supplied platform descriptions and the original same-volume rename claim.</summary>
/// <remarks>2026-12-13: TR-MEDIAWORKFLOW-ARCH-001#ac-contract and TR-RECORDS-ARCH-001#ac-litedb-c4-entities and TEST-RECORDS-002 reject optical semantics drifting across C4, inventory and the rendered entity.</remarks>
public sealed class LiteDbMediaJobPublicationSemanticsMockTests
{
    private const string Linux = "Linux Path is a logical reservation locator for an anonymous same-volume file. " +
        "The final name is its first link from the verified descriptor.";
    private const string Windows = "Windows Path names the actual same-volume temporary file. The owner renames the verified held handle.";
    private const string Legacy = "Legacy named transfers retain their actual scoped temporary path.";
    private const string Optional = "Older rows omit the optional transfer.";
    private const string IndependentProof = Linux + " " + Windows + " " + Legacy + " " + Optional +
        " The pending checkpoint records Path and BirthIdentity before publication.";
    private const string StaleRename = "An optional disc transfer carries the same-volume temporary path and the filesystem birth identity recorded before rename. " +
        "Older rows omit the optional transfer.";

    [Theory]
    [InlineData("C4 model")]
    [InlineData("generated inventory")]
    [InlineData("rendered entity")]
    public void PreservesIndependentLinuxWindowsAndLegacyMeanings(string artifact) =>
        VerifyDescription(Observe(artifact, IndependentProof), artifact);

    [Theory]
    [InlineData("C4 model", "Linux", "Linux logical reservation")]
    [InlineData("generated inventory", "Linux", "Linux logical reservation")]
    [InlineData("rendered entity", "Linux", "Linux logical reservation")]
    [InlineData("C4 model", "Linux rename", "Linux first link")]
    [InlineData("generated inventory", "Windows logical", "Windows actual same-volume path")]
    [InlineData("rendered entity", "Windows pathname move", "Windows held-handle rename")]
    [InlineData("C4 model", "legacy locator", "legacy named transfer")]
    [InlineData("generated inventory", "required transfer", "older optional transfer omission")]
    [InlineData("rendered entity", "no checkpoint", "exact Path and BirthIdentity checkpoint")]
    public void RejectsWrongTransferMeaningAtTheExactArtifact(string artifact, string fault, string reason)
    {
        var observation = fault switch
        {
            "Linux" => StaleRename,
            "Linux rename" => IndependentProof.Replace("first link from the verified descriptor", "pathname rename", StringComparison.Ordinal),
            "Windows logical" => IndependentProof.Replace(Windows, "Windows uses a logical name and renames the verified held handle.", StringComparison.Ordinal),
            "Windows pathname move" => IndependentProof.Replace("renames the verified held handle", "moves the reopened pathname", StringComparison.Ordinal),
            "legacy locator" => IndependentProof.Replace(Legacy, "Legacy names are logical.", StringComparison.Ordinal),
            "required transfer" => IndependentProof.Replace(Optional, "All rows require a transfer.", StringComparison.Ordinal),
            "no checkpoint" => IndependentProof.Replace("Path and BirthIdentity before publication", "a path afterward", StringComparison.Ordinal),
            _ => throw new ArgumentOutOfRangeException(nameof(fault))
        };
        var error = Assert.ThrowsAny<XunitException>(() => VerifyDescription(Observe(artifact, observation), artifact));
        Assert.StartsWith(artifact + " must preserve " + reason, error.Message, StringComparison.Ordinal);
    }

    private static string Observe(string artifact, string text)
    {
        if (!string.Equals(artifact, "rendered entity", StringComparison.Ordinal))
            return text;

        var split = text.Split(". ", StringSplitOptions.RemoveEmptyEntries);
        XNamespace ns = "http://www.w3.org/2000/svg";
        var svg = new XElement(ns + "svg",
            new XElement(ns + "g", new XAttribute("class", "entity"), new XElement(ns + "text", "Desktop / unrelated " + IndependentProof)),
            new XElement(ns + "g", new XAttribute("class", "entity"), new XElement(ns + "text", "Desktop \u00a0 / \u00a0 media_jobs"),
                split.Select((row, index) => new XElement(ns + "text", index < split.Length - 1 ? row + "." : row))));
        return ReadRenderedMediaJobDescription(svg.ToString());
    }
}
