using DevTools.Core.Model;
using DevTools.Scan;
using DevTools.Scan.Parsers;
using Xunit;

namespace DevTools.Tests;

public sealed class ContainerDriftTests
{
    private static ProjectContext Run(string path, string content, params Requirement[] earlier)
    {
        var context = ProjectContextFactory.Create(new InMemoryProjectFileSystem().File(path, content));
        foreach (var requirement in earlier)
        {
            context.Requirements.Add(requirement);
            context.Tag(ToolKinds.EcosystemOf(requirement.Tool));
        }
        new ContainerParser().Extract(context);
        return context;
    }

    private static Requirement Pin(ToolKind tool, string raw, string file = ".nvmrc") =>
        Requirement.Pinned(tool, raw, Provenance.FileOf(file, 1));

    [Fact]
    public void LiteralDockerfileTagBecomesAnAdvisoryRequirementWithItsLine()
    {
        var context = Run("Dockerfile", """
            # syntax=docker/dockerfile:1
            FROM node:20-alpine AS build
            RUN npm ci
            """, Pin(ToolKind.Node, "20"));

        var advisory = Assert.Single(context.Requirements, r => r.Strength == RequirementStrength.Advisory && r.Tool == ToolKind.Node);
        Assert.Equal("20", advisory.Raw);
        Assert.Equal("Dockerfile", advisory.Provenance.FilePath);
        Assert.Equal(2, advisory.Provenance.Line);
        Assert.Equal("FROM", advisory.Provenance.Key);
        Assert.Equal(4, advisory.Precedence);
        Assert.DoesNotContain(context.Diagnostics, d => d.Code == "container-drift");
    }

    [Fact]
    public void DifferentDockerfileTagRaisesAContainerDriftWarning()
    {
        var local = Pin(ToolKind.Node, "18");
        var context = Run("Dockerfile", """
            FROM node:20-alpine
            """, local);

        var drift = Assert.Single(context.Diagnostics, d => d.Code == "container-drift");
        Assert.Equal(DiagnosticSeverity.Warning, drift.Severity);
        Assert.Contains("18", drift.Message);
        Assert.Contains("20", drift.Message);
        Assert.Equal("Dockerfile", drift.FilePath);
        Assert.Equal(1, drift.Line);

        // The local pin is untouched and keeps its higher precedence than the container declaration.
        var pinned = Assert.Single(context.Requirements, r => r.Tool == ToolKind.Node && r.Strength == RequirementStrength.Pinned);
        Assert.Same(local, pinned);
        Assert.Equal(1, pinned.Precedence);
        Assert.Equal(RequirementStrength.Advisory, Assert.Single(context.Requirements, r => r.Tool == ToolKind.Node && !ReferenceEquals(r, local)).Strength);
    }

    [Fact]
    public void MatchingAndCompatibleLocalDeclarationsDoNotWarn()
    {
        Assert.DoesNotContain(
            Run("Dockerfile", "FROM node:20\n", Pin(ToolKind.Node, "20")).Diagnostics,
            d => d.Code == "container-drift");

        var floor = Requirement.Declared(ToolKind.Node, ">=18", Provenance.FileOf("package.json", 1));
        Assert.DoesNotContain(
            Run("Dockerfile", "FROM node:20\n", floor).Diagnostics,
            d => d.Code == "container-drift");
    }

    [Theory]
    [InlineData("FROM node\n")]
    [InlineData("FROM node:latest\n")]
    [InlineData("FROM node:lts-iron\n")]
    [InlineData("FROM node:20.x\n")]
    [InlineData("FROM node:${NODE_VERSION}\n")]
    [InlineData("FROM node:$NODE_VERSION\n")]
    [InlineData("FROM ${BASE_IMAGE}\n")]
    [InlineData("FROM --platform=$BUILDPLATFORM\n")]
    public void UntaggedVariableAndFloatingReferencesAreSkipped(string dockerfile)
    {
        var context = Run("Dockerfile", dockerfile, Pin(ToolKind.Node, "18"));
        Assert.DoesNotContain(context.Requirements, r => r.Strength == RequirementStrength.Advisory);
        Assert.DoesNotContain(context.Diagnostics, d => d.Code == "container-drift");
    }

    [Fact]
    public void PlatformFlagIsIgnoredAndTheImageAfterItIsStillRead()
    {
        var context = Run("Dockerfile", "FROM --platform=$BUILDPLATFORM node:20 AS build\n", Pin(ToolKind.Node, "18"));
        var drift = Assert.Single(context.Diagnostics, d => d.Code == "container-drift");
        Assert.Equal(1, drift.Line);
    }

    [Fact]
    public void DigestPinnedImageStillReadsItsTag()
    {
        var context = Run("Dockerfile",
            "FROM node:20@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef\n",
            Pin(ToolKind.Node, "18"));
        Assert.Single(context.Diagnostics, d => d.Code == "container-drift");
    }

    [Fact]
    public void MultiStageDockerfileReportsTheConflictingStageWithItsLine()
    {
        var context = Run("Dockerfile", """
            FROM node:18-alpine AS build
            RUN npm ci
            FROM node:20-alpine AS runtime
            FROM build AS final
            """, Pin(ToolKind.Node, "20"));

        var drift = Assert.Single(context.Diagnostics, d => d.Code == "container-drift");
        Assert.Equal(1, drift.Line);
        Assert.Contains("18", drift.Message);
        Assert.Contains("20", drift.Message);
        Assert.Equal(2, context.Requirements.Count(r => r.Strength == RequirementStrength.Advisory));
    }

    [Fact]
    public void RepeatedStageVersionsAndStageAliasesAreNotRecordedAsSecondDeclarations()
    {
        var context = Run("Dockerfile", """
            FROM node:18-alpine AS build
            FROM node:18-alpine AS test
            FROM build AS final
            """, Pin(ToolKind.Node, "18"));

        Assert.DoesNotContain(context.Diagnostics, d => d.Code == "container-drift");
        Assert.Single(context.Requirements, r => r.Strength == RequirementStrength.Advisory && r.Tool == ToolKind.Node);
    }

    [Fact]
    public void DevcontainerImageDriftUsesTheImageLine()
    {
        var devcontainer = """
            {
              "name": "dev",
              "image": "mcr.microsoft.com/devcontainers/typescript-node:1-20-bookworm"
            }
            """;

        var context = Run(".devcontainer/devcontainer.json", devcontainer, Pin(ToolKind.Node, "18"));
        var drift = Assert.Single(context.Diagnostics, d => d.Code == "container-drift");
        Assert.Equal(".devcontainer/devcontainer.json", drift.FilePath);
        Assert.Equal(3, drift.Line);
        Assert.Contains("20", drift.Message);
        Assert.Contains("18", drift.Message);
    }

    [Fact]
    public void DevcontainerFeatureVersionDriftUsesTheVersionLine()
    {
        var devcontainer = """
            {
              "image": "mcr.microsoft.com/devcontainers/base:ubuntu",
              "features": {
                "ghcr.io/devcontainers/features/python:1": {
                  "version": "3.12"
                }
              }
            }
            """;

        var context = Run(".devcontainer/devcontainer.json", devcontainer, Pin(ToolKind.Python, "3.11", ".python-version"));
        var drift = Assert.Single(context.Diagnostics, d => d.Code == "container-drift");
        Assert.Equal(".devcontainer/devcontainer.json", drift.FilePath);
        Assert.Equal(5, drift.Line);
        Assert.Contains("3.12", drift.Message);
        Assert.Contains("3.11", drift.Message);

        var advisory = Assert.Single(context.Requirements, r => r.Strength == RequirementStrength.Advisory && r.Tool == ToolKind.Python);
        Assert.Equal("3.12", advisory.Raw);
        Assert.Equal(".devcontainer/devcontainer.json", advisory.Provenance.FilePath);
        Assert.Equal(5, advisory.Provenance.Line);
    }

    [Fact]
    public void DevcontainerMatchingFeatureDoesNotWarn()
    {
        var devcontainer = """
            {
              "features": {
                "ghcr.io/devcontainers/features/node:1": {
                  "version": "20"
                }
              }
            }
            """;

        var context = Run(".devcontainer/devcontainer.json", devcontainer, Pin(ToolKind.Node, "20"));
        Assert.DoesNotContain(context.Diagnostics, d => d.Code == "container-drift");
        Assert.Equal("20", Assert.Single(context.Requirements, r => r.Strength == RequirementStrength.Advisory).Raw);
    }

    [Fact]
    public void DevcontainerVariableAndFloatingFeatureVersionsAreSkipped()
    {
        var devcontainer = """
            {
              "image": "node:${NODE_VERSION}",
              "features": {
                "ghcr.io/devcontainers/features/node:1": {
                  "version": "latest"
                },
                "ghcr.io/devcontainers/features/python:1": {
                  "version": "${PYTHON_VERSION}"
                }
              }
            }
            """;

        var context = Run(".devcontainer/devcontainer.json", devcontainer, Pin(ToolKind.Node, "18"), Pin(ToolKind.Python, "3.11", ".python-version"));
        Assert.DoesNotContain(context.Requirements, r => r.Strength == RequirementStrength.Advisory);
        Assert.DoesNotContain(context.Diagnostics, d => d.Code == "container-drift");
    }

    [Fact]
    public void NoLocalDeclarationMeansNothingToCompareAgainst()
    {
        var context = Run("Dockerfile", "FROM node:20\n");
        Assert.DoesNotContain(context.Diagnostics, d => d.Code == "container-drift");
        Assert.DoesNotContain(context.Requirements, r => r.Tool == ToolKind.Node);
    }

    [Fact]
    public void RuntimesOutsideTheProjectsEcosystemsAreIgnored()
    {
        // A Node project whose Dockerfile also carries Python for a tooling stage must not become a Python project.
        var context = Run("Dockerfile", "FROM python:3.12-slim AS tools\n", Pin(ToolKind.Node, "20"));
        Assert.DoesNotContain(context.Requirements, r => r.Tool == ToolKind.Python);
        Assert.DoesNotContain(context.Diagnostics, d => d.Code == "container-drift");
    }

    [Fact]
    public void JavaBaseImageDriftIsReportedByTheContainerParser()
    {
        var context = Run("Dockerfile", "FROM eclipse-temurin:17-jdk AS build\n", Pin(ToolKind.Jdk, "21", ".java-version"));
        var drift = Assert.Single(context.Diagnostics, d => d.Code == "container-drift");
        Assert.Contains("17", drift.Message);
        Assert.Contains("21", drift.Message);
    }

    [Fact]
    public void UnsupportedBaseImagesAreIgnored()
    {
        var context = Run("Dockerfile", "FROM ubuntu:22.04\nFROM scratch\nFROM postgres:16\n", Pin(ToolKind.Node, "20"));
        Assert.DoesNotContain(context.Requirements, r => r.Strength == RequirementStrength.Advisory);
        Assert.DoesNotContain(context.Diagnostics, d => d.Code == "container-drift");
    }

    [Fact]
    public void InvalidDevcontainerJsonIsWarnedNotTreatedAsDrift()
    {
        var context = Run(".devcontainer/devcontainer.json", "{ not json", Pin(ToolKind.Node, "20"));
        Assert.Contains(context.Diagnostics, d => d.Code == "invalid-manifest");
        Assert.DoesNotContain(context.Diagnostics, d => d.Code == "container-drift");
    }
}

public sealed class ContainerDriftRecordTests
{
    [Fact]
    public void ContainerDriftIsAProblemButDoesNotMakeTheProjectIncomplete()
    {
        var record = new ProjectRecord { Diagnostics = [Diagnostic.Warn(ProjectRecord.ContainerDriftCode, "Dockerfile base image declares node 20")] };
        Assert.True(record.HasContainerDrift);
        Assert.False(record.HasCiDrift);
        Assert.False(record.Incomplete);
    }

    [Fact]
    public void OtherWarningsStillMeanIncomplete()
    {
        var record = new ProjectRecord { Diagnostics = [Diagnostic.Warn("parser-failed", "x")] };
        Assert.False(record.HasContainerDrift);
        Assert.True(record.Incomplete);
    }
}
