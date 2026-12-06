using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace Redu.Sandbox.Tests;

// What a public release needs (Apache-2.0, a public repository): the LICENSE, the package's metadata, the README's install
// and license lines, and no wording that says the package is unpublished, a preview or not open source. Words this file
// must not hold itself are written in parts, as NoDashesTests.cs writes its dashes as code points, and each check has a
// known positive, so a check that matches nothing cannot pass.
public class PublishReadyTests
{
    private static readonly HashSet<string> Skipped = new(StringComparer.Ordinal) { ".git", "bin", "obj", "artifacts", "TestResults", ".vs" };

    private static string Read(params string[] parts) =>
        File.ReadAllText(Path.Combine(new[] { Repo.Root() }.Concat(parts).ToArray()), Encoding.UTF8).Replace("\r", "");

    /// <summary>Every file of the repo except git's own and build output, relative to its root.</summary>
    private static List<string> RepoFiles()
    {
        string root = Repo.Root();
        var files = new List<string>();
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            string dir = stack.Pop();
            foreach (string sub in Directory.GetDirectories(dir))
            {
                if (!Skipped.Contains(Path.GetFileName(sub)))
                {
                    stack.Push(sub);
                }
            }
            files.AddRange(Directory.GetFiles(dir));
        }
        return files.Select(p => Path.GetRelativePath(root, p).Replace('\\', '/')).ToList();
    }

    /// <summary>The repo's files whose text matches the pattern.</summary>
    private static List<string> FilesMatching(Regex re) =>
        RepoFiles().Where(p => re.IsMatch(File.ReadAllText(Path.Combine(Repo.Root(), p), Encoding.UTF8))).ToList();

    /// <summary>The text a customer reads: the README, the reference, and the source whose documentation comments ship in the package.</summary>
    private static List<(string Name, string Text)> CustomerFacing()
    {
        var all = new List<(string, string)> { ("README.md", Read("README.md")), ("docs/reference.md", Read("docs", "reference.md")), ("Redu.Sandbox.Sdk.csproj", Read("src", "Redu.Sandbox.Sdk", "Redu.Sandbox.Sdk.csproj")) };
        foreach (string p in Directory.GetFiles(Path.Combine(Repo.Root(), "src", "Redu.Sandbox.Sdk"), "*.cs"))
        {
            all.Add((Path.GetFileName(p), File.ReadAllText(p, Encoding.UTF8)));
        }
        return all;
    }

    [Fact]
    public void TheLicenseIsTheStandardApacheLicenseWithReduCloudLtdInItsNotice()
    {
        string license = Read("LICENSE");
        Assert.StartsWith("\n                                 Apache License\n                           Version 2.0, January 2004\n", license);
        Assert.Contains("TERMS AND CONDITIONS FOR USE, REPRODUCTION, AND DISTRIBUTION", license);
        Assert.Contains("END OF TERMS AND CONDITIONS", license);
        Assert.Contains("\n   Copyright 2026 REDU CLOUD LTD\n", license);
        Assert.Contains("http://www.apache.org/licenses/LICENSE-2.0", license);
        Assert.DoesNotContain("[yyyy]", license);
        Assert.DoesNotContain("[name of copyright owner]", license);
        // byte for byte the LICENSE of the other redu sandbox SDKs (redu-sandbox-sdk-ruby, -java), with LF line ends
        Assert.Equal("3c20bd753d34d90f9804bdc0404ee8ea3d6b6e059a4f314f6ec0600698589201",
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(license))).ToLowerInvariant());
    }

    [Fact]
    public void ThePackageCarriesItsLicenseAndPublishingMetadata()
    {
        XDocument csproj = XDocument.Parse(Read("src", "Redu.Sandbox.Sdk", "Redu.Sandbox.Sdk.csproj"));
        string Prop(string name) => csproj.Descendants(name).Single().Value;
        Assert.Equal("Redu.Sandbox.Sdk", Prop("PackageId"));
        Assert.Equal("0.1.1", Prop("Version"));
        Assert.Equal(ReduClient.Version, Prop("Version"));
        Assert.Equal("Apache-2.0", Prop("PackageLicenseExpression"));
        Assert.Empty(csproj.Descendants("PackageLicenseFile"));
        Assert.Empty(csproj.Descendants("PackageLicenseUrl"));
        Assert.Equal("REDU CLOUD LTD", Prop("Authors"));
        Assert.Equal("REDU CLOUD LTD", Prop("Company"));
        Assert.Equal("Copyright 2026 REDU CLOUD LTD", Prop("Copyright"));
        Assert.Equal("https://redu.cloud", Prop("PackageProjectUrl"));
        Assert.Equal("https://github.com/redu-cloud/redu-sandbox-sdk-dotnet", Prop("RepositoryUrl"));
        Assert.Equal("git", Prop("RepositoryType"));
        Assert.Equal("README.md", Prop("PackageReadmeFile"));
        Assert.Contains("sandbox", Prop("PackageTags").Split(';'));
        string description = Prop("Description");
        Assert.StartsWith("A .NET client for the redu.cloud sandbox API", description);
        Assert.DoesNotContain("preview", description, StringComparison.OrdinalIgnoreCase);
        // the README goes into the package as its readme, and the LICENSE beside it
        List<(string?, string?)> packed = csproj.Descendants("None")
            .Where(n => (string?)n.Attribute("Pack") == "true")
            .Select(n => ((string?)n.Attribute("Include"), (string?)n.Attribute("PackagePath")))
            .ToList();
        Assert.Contains(("../../README.md", "/"), packed);
        Assert.Contains(("../../LICENSE", "/"), packed);
    }

    [Fact]
    public void TheReadmeSaysHowToInstallItAndItsLicense()
    {
        string md = Read("README.md");
        Assert.Contains("\ndotnet add package Redu.Sandbox.Sdk\n", md);
        Assert.Contains("<PackageReference Include=\"Redu.Sandbox.Sdk\" Version=\"" + ReduClient.Version + "\" />", md);
        Assert.Contains("\nLicense: Apache-2.0", md);
        Assert.Contains("https://docs.redu.cloud/Services/sandboxes", md);
        Assert.Contains("\n## More\n", md);
        Assert.Contains("Copyright 2026 REDU CLOUD LTD", md);
        foreach (string stale in new[] { "not published", "unpublished", "until the package is published", "preview", "not done yet", "choose a license", "private repo" })
        {
            Assert.DoesNotContain(stale, md, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void NoFileCallsTheCodeClosedSource()
    {
        var closed = new Regex(string.Join("|", "propri" + "etary", "UNLIC" + "ENSED", "LicenseRef-" + "Propri"), RegexOptions.IgnoreCase);
        Assert.Matches(closed, "License: " + "Propri" + "etary"); // a known positive
        List<string> found = FilesMatching(closed);
        Assert.True(found.Count == 0, "closed-source wording in: " + string.Join(", ", found));
    }

    [Fact]
    public void NoExampleAddressIsOnTheCloudsOwnNetwork()
    {
        // an example address is 203.0.113.20 (RFC 5737), never one of 10.50.x.x
        var internalAddress = new Regex(@"\b10\.50\.\d{1,3}\.\d{1,3}\b");
        Assert.Matches(internalAddress, "public_address " + "10." + "50.64.20"); // a known positive
        List<string> found = FilesMatching(internalAddress);
        Assert.True(found.Count == 0, "an address of 10.50.x.x in: " + string.Join(", ", found));
    }

    [Fact]
    public void CustomerFacingTextNamesNoPartOfTheInfrastructure()
    {
        var names = new Regex(@"\b(" + string.Join("|", "Open" + "Stack", "No" + "va", "Ce" + "ph", "He" + "at", "Oct" + "avia") + @")\b", RegexOptions.IgnoreCase);
        Assert.Matches(names, "a " + "No" + "va server"); // a known positive
        List<(string Name, string Text)> files = CustomerFacing();
        Assert.Contains(files, f => f.Name == "Inputs.cs");
        List<string> found = files.Where(f => names.IsMatch(f.Text)).Select(f => f.Name).ToList();
        Assert.True(found.Count == 0, "a part of the infrastructure is named in: " + string.Join(", ", found));
    }

    [Fact]
    public void NoTextPromisesThatReduKeepsNoSecretValue()
    {
        // a secret's value is never shown back, but to keep the sandbox through the platform's maintenance it is written
        // into the sandbox's saved state on its server
        foreach ((string name, string text) in CustomerFacing())
        {
            Assert.False(text.Contains("keeps no value", StringComparison.OrdinalIgnoreCase), name + " promises that redu keeps no value");
            Assert.False(text.Contains("A value is never stored", StringComparison.Ordinal), name + " promises that a value is never stored");
        }
        string md = Regex.Replace(Read("docs", "reference.md"), @"\s+", " ");
        Assert.Contains("A value is never shown back: it lives in the sandbox's own memory, and to keep the sandbox through the platform's maintenance", md);
        Assert.Contains("readable by the platform only, and removed when the sandbox is brought back", md);
        string inputs = Regex.Replace(Read("src", "Redu.Sandbox.Sdk", "Inputs.cs"), @"\s+///\s+", " ");
        Assert.Contains("it is written into the sandbox's saved state on the server it runs on, readable by the platform only", inputs);
    }
}
