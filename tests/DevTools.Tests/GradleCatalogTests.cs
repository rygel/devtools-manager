using DevTools.Core.Model;
using DevTools.Scan;
using DevTools.Scan.Parsers;
using Xunit;

namespace DevTools.Tests;

public sealed class GradleCatalogTests
{
    private static ProjectContext ExtractJava(InMemoryProjectFileSystem fs)
    {
        var context = ProjectContextFactory.Create(fs);
        new JavaParser().Extract(context);
        return context;
    }

    [Fact]
    public void AppliedPluginAliasesResolveLiteralAndVersionRef()
    {
        var context = ExtractJava(new InMemoryProjectFileSystem()
            .File("build.gradle.kts", """
                plugins {
                    alias(libs.plugins.kotlin.jvm)
                    alias(libs.plugins.kotlin.android)
                }
                """)
            .File("gradle/libs.versions.toml", """
                [versions]
                kotlin = "2.1.20"
                [plugins]
                kotlin-jvm = { id = "org.jetbrains.kotlin.jvm", version.ref = "kotlin" }
                kotlin-android = { id = "org.jetbrains.kotlin.android", version = "2.1.21" }
                """));

        var kotlin = context.Requirements.Where(r => r.Tool == ToolKind.Kotlin).ToList();
        Assert.Contains(kotlin, r => r.Raw == "2.1.20" && r.Provenance.FilePath == "gradle/libs.versions.toml" && r.Provenance.Line == 2);
        Assert.Contains(kotlin, r => r.Raw == "2.1.21" && r.Provenance.FilePath == "gradle/libs.versions.toml");
    }

    [Fact]
    public void PluginAliasRichVersionTableUsesRequire()
    {
        var context = ExtractJava(new InMemoryProjectFileSystem()
            .File("build.gradle.kts", "plugins { alias(libs.plugins.kotlin.jvm) }\n")
            .File("gradle/libs.versions.toml", """
                [plugins]
                kotlin-jvm = { id = "org.jetbrains.kotlin.jvm", version = { strictly = "2.1.0", require = "2.1.20", prefer = "2.1.21" } }
                """));

        var kotlin = Assert.Single(context.Requirements, r => r.Tool == ToolKind.Kotlin);
        Assert.Equal("2.1.20", kotlin.Raw);
    }

    [Fact]
    public void MultilineCatalogEntriesAreParsed()
    {
        var context = ExtractJava(new InMemoryProjectFileSystem()
            .File("build.gradle.kts", "plugins { alias(libs.plugins.kotlin.jvm) }\n")
            .File("gradle/libs.versions.toml", """
                [versions]
                kotlin = {
                    strictly = "2.1.0",
                    require = "2.1.20"
                }
                [plugins]
                kotlin-jvm = {
                    id = "org.jetbrains.kotlin.jvm",
                    version.ref = "kotlin"
                }
                """));

        var kotlin = Assert.Single(context.Requirements, r => r.Tool == ToolKind.Kotlin);
        Assert.Equal("2.1.20", kotlin.Raw);
    }

    [Fact]
    public void ScalaLibraryCatalogVersionRefIsResolved()
    {
        var context = ExtractJava(new InMemoryProjectFileSystem()
            .File("build.gradle.kts", """
                dependencies {
                    implementation(libs.scala3.library)
                }
                """)
            .File("gradle/libs.versions.toml", """
                [versions]
                scala = "3.3.1"
                [libraries]
                scala3-library = { group = "org.scala-lang", name = "scala3-library_3", version.ref = "scala" }
                """));

        var scala = Assert.Single(context.Requirements, r => r.Tool == ToolKind.Scala);
        Assert.Equal("3.3.1", scala.Raw);
        Assert.Equal("gradle/libs.versions.toml", scala.Provenance.FilePath);
        Assert.Equal(2, scala.Provenance.Line);
    }

    [Fact]
    public void ScalaLibraryCatalogLiteralAndStringNotationAreResolved()
    {
        var context = ExtractJava(new InMemoryProjectFileSystem()
            .File("build.gradle.kts", """
                dependencies {
                    implementation(libs.scala.library)
                    implementation(libs.scala3.library)
                }
                """)
            .File("gradle/libs.versions.toml", """
                [libraries]
                scala-library = "org.scala-lang:scala-library:2.13.14"
                scala3-library = { module = "org.scala-lang:scala3-library_3", version = "3.4.2" }
                """));

        var scala = context.Requirements.Where(r => r.Tool == ToolKind.Scala).Select(r => r.Raw).ToList();
        Assert.Contains("2.13.14", scala);
        Assert.Contains("3.4.2", scala);
    }

    [Fact]
    public void ScalaLibraryCatalogRichVersionUsesRequire()
    {
        var context = ExtractJava(new InMemoryProjectFileSystem()
            .File("build.gradle.kts", """
                dependencies {
                    implementation(libs.scala3.library)
                }
                """)
            .File("gradle/libs.versions.toml", """
                [libraries]
                scala3-library = { module = "org.scala-lang:scala3-library_3", version = { strictly = "3.4.0", require = "3.4.2", prefer = "3.4.3" } }
                """));

        var scala = Assert.Single(context.Requirements, r => r.Tool == ToolKind.Scala);
        Assert.Equal("3.4.2", scala.Raw);
    }

    [Fact]
    public void ScalaLibraryCatalogBundleResolvesMemberVersion()
    {
        var context = ExtractJava(new InMemoryProjectFileSystem()
            .File("build.gradle.kts", """
                dependencies {
                    implementation(libs.bundles.scala)
                }
                """)
            .File("gradle/libs.versions.toml", """
                [versions]
                scala = "3.3.1"
                [libraries]
                scala3-library = { group = "org.scala-lang", name = "scala3-library_3", version.ref = "scala" }
                guava = { group = "com.google.guava", name = "guava", version = "33.0.0-jre" }
                [bundles]
                scala = ["scala3-library", "guava"]
                """));

        var scala = Assert.Single(context.Requirements, r => r.Tool == ToolKind.Scala);
        Assert.Equal("3.3.1", scala.Raw);
    }

    [Fact]
    public void RichVersionWithoutRequireForKotlinAliasIsReportedNotGuessed()
    {
        var context = ExtractJava(new InMemoryProjectFileSystem()
            .File("build.gradle.kts", """
                plugins {
                    alias(libs.plugins.kotlin.jvm)
                }
                """)
            .File("gradle/libs.versions.toml", """
                [versions]
                kotlin = { strictly = "2.1.20", prefer = "2.1.21" }
                [plugins]
                kotlin-jvm = { id = "org.jetbrains.kotlin.jvm", version.ref = "kotlin" }
                """));

        Assert.DoesNotContain(context.Requirements, r => r.Tool == ToolKind.Kotlin);
        Assert.Contains(context.Diagnostics, d => d.Code == "catalog-version-unresolved");
    }

    [Fact]
    public void RichVersionWithoutRequireForScalaLibraryIsReportedNotGuessed()
    {
        var context = ExtractJava(new InMemoryProjectFileSystem()
            .File("build.gradle.kts", "dependencies { implementation(libs.scala3.library) }\n")
            .File("gradle/libs.versions.toml", """
                [libraries]
                scala3-library = { group = "org.scala-lang", name = "scala3-library_3", version = { strictly = "3.3.1" } }
                """));

        Assert.DoesNotContain(context.Requirements, r => r.Tool == ToolKind.Scala);
        Assert.Contains(context.Diagnostics, d => d.Code == "catalog-version-unresolved");
    }

    [Theory]
    [InlineData("kotlin = someComputedVariable")]
    [InlineData("kotlin = \"2.${patch}\"")]
    [InlineData("kotlin = { require = someComputedVariable }")]
    public void ComputedCatalogVersionIsReportedNotInvented(string versionLine)
    {
        var context = ExtractJava(new InMemoryProjectFileSystem()
            .File("build.gradle.kts", "plugins { alias(libs.plugins.kotlin.jvm) }\n")
            .File("gradle/libs.versions.toml", $$"""
                [versions]
                {{versionLine}}
                [plugins]
                kotlin-jvm = { id = "org.jetbrains.kotlin.jvm", version.ref = "kotlin" }
                """));

        Assert.DoesNotContain(context.Requirements, r => r.Tool == ToolKind.Kotlin);
        Assert.Contains(context.Diagnostics, d => d.Code == "catalog-version-unresolved");
    }

    [Fact]
    public void ComputedScalaLibraryVersionIsReportedNotInvented()
    {
        var context = ExtractJava(new InMemoryProjectFileSystem()
            .File("build.gradle.kts", "dependencies { implementation(libs.scala3.library) }\n")
            .File("gradle/libs.versions.toml", """
                [libraries]
                scala3-library = { group = "org.scala-lang", name = "scala3-library_3", version = { require = "${scalaVersion}" } }
                """));

        Assert.DoesNotContain(context.Requirements, r => r.Tool == ToolKind.Scala);
        Assert.Contains(context.Diagnostics, d => d.Code == "catalog-version-unresolved");
    }

    [Fact]
    public void MissingVersionRefEmitsDiagnostic()
    {
        var context = ExtractJava(new InMemoryProjectFileSystem()
            .File("build.gradle.kts", "dependencies { implementation(libs.scala3.library) }\n")
            .File("gradle/libs.versions.toml", """
                [libraries]
                scala3-library = { group = "org.scala-lang", name = "scala3-library_3", version.ref = "missing" }
                """));

        Assert.DoesNotContain(context.Requirements, r => r.Tool == ToolKind.Scala);
        Assert.Contains(context.Diagnostics, d => d.Code == "catalog-version-unresolved");
    }

    [Fact]
    public void JavaToolchainResolvesCatalogVersionReference()
    {
        var context = ExtractJava(new InMemoryProjectFileSystem()
            .File("build.gradle.kts", """
                java {
                    toolchain {
                        languageVersion = JavaLanguageVersion.of(libs.versions.java.get())
                    }
                }
                """)
            .File("gradle/libs.versions.toml", """
                [versions]
                java = "21"
                """));

        var jdk = Assert.Single(context.Requirements, r => r.Tool == ToolKind.Jdk);
        Assert.Equal("21", jdk.Raw);
        Assert.Equal("gradle/libs.versions.toml", jdk.Provenance.FilePath);
        Assert.Equal(2, jdk.Provenance.Line);
    }

    [Fact]
    public void JvmToolchainResolvesRichCatalogVersionRequire()
    {
        var context = ExtractJava(new InMemoryProjectFileSystem()
            .File("build.gradle.kts", """
                kotlin {
                    jvmToolchain(libs.versions.jdk.get().toInteger())
                }
                """)
            .File("gradle/libs.versions.toml", """
                [versions]
                jdk = { strictly = "17", require = "21", prefer = "21" }
                """));

        var jdk = Assert.Single(context.Requirements, r => r.Tool == ToolKind.Jdk);
        Assert.Equal("21", jdk.Raw);
    }

    [Fact]
    public void JavaToolchainUnresolvedCatalogVersionIsReported()
    {
        var context = ExtractJava(new InMemoryProjectFileSystem()
            .File("build.gradle.kts", """
                java {
                    toolchain {
                        languageVersion = JavaLanguageVersion.of(libs.versions.java.get())
                    }
                }
                """)
            .File("gradle/libs.versions.toml", """
                [versions]
                java = { strictly = "21" }
                """));

        Assert.DoesNotContain(context.Requirements, r => r.Tool == ToolKind.Jdk);
        Assert.Contains(context.Diagnostics, d => d.Code == "catalog-version-unresolved");
    }

    [Fact]
    public void JavaToolchainMissingCatalogVersionAliasIsReported()
    {
        var context = ExtractJava(new InMemoryProjectFileSystem()
            .File("build.gradle.kts", "java { toolchain { languageVersion = JavaLanguageVersion.of(libs.versions.java.get()) } }\n")
            .File("gradle/libs.versions.toml", """
                [versions]
                kotlin = "2.1.20"
                """));

        Assert.DoesNotContain(context.Requirements, r => r.Tool == ToolKind.Jdk);
        Assert.Contains(context.Diagnostics, d => d.Code == "catalog-version-unresolved");
    }

    [Theory]
    [InlineData("gradle/custom.versions.toml")]
    [InlineData("catalogs/shared.versions.toml")]
    public void CustomCatalogFileDeclaredInSettingsIsRead(string catalogPath)
    {
        var context = ExtractJava(new InMemoryProjectFileSystem()
            .File("settings.gradle.kts", $$"""
                dependencyResolutionManagement {
                    versionCatalogs {
                        create("libs") {
                            from(files("{{catalogPath}}"))
                        }
                    }
                }
                """)
            .File("build.gradle.kts", "plugins { alias(libs.plugins.kotlin.jvm) }\n")
            .File(catalogPath, """
                [versions]
                kotlin = "2.1.20"
                [plugins]
                kotlin-jvm = { id = "org.jetbrains.kotlin.jvm", version.ref = "kotlin" }
                """));

        var kotlin = Assert.Single(context.Requirements, r => r.Tool == ToolKind.Kotlin);
        Assert.Equal("2.1.20", kotlin.Raw);
        Assert.Equal(catalogPath, kotlin.Provenance.FilePath);
    }

    [Theory]
    [InlineData("gradle/extra.versions.toml")]
    [InlineData("gradle/catalogs/extra.versions.toml")]
    public void AdditionalTomlCatalogUnderGradleIsDiscovered(string catalogPath)
    {
        var context = ExtractJava(new InMemoryProjectFileSystem()
            .File("build.gradle.kts", "plugins { alias(libs.plugins.kotlin.jvm) }\n")
            .File(catalogPath, """
                [versions]
                kotlin = "2.1.20"
                [plugins]
                kotlin-jvm = { id = "org.jetbrains.kotlin.jvm", version.ref = "kotlin" }
                """));

        var kotlin = Assert.Single(context.Requirements, r => r.Tool == ToolKind.Kotlin);
        Assert.Equal("2.1.20", kotlin.Raw);
    }

    [Fact]
    public void CustomCatalogNamespaceIsRead()
    {
        var context = ExtractJava(new InMemoryProjectFileSystem()
            .File("settings.gradle", """
                dependencyResolutionManagement {
                    versionCatalogs {
                        create('tools') {
                            from(files('catalogs/tools.versions.toml'))
                        }
                    }
                }
                """)
            .File("build.gradle.kts", "plugins { alias(tools.plugins.kotlin.jvm) }\n")
            .File("catalogs/tools.versions.toml", """
                [versions]
                kotlin = "2.1.20"
                [plugins]
                kotlin-jvm = { id = "org.jetbrains.kotlin.jvm", version.ref = "kotlin" }
                """));

        var kotlin = Assert.Single(context.Requirements, r => r.Tool == ToolKind.Kotlin);
        Assert.Equal("2.1.20", kotlin.Raw);
    }

    [Fact]
    public void ComputedSettingsCatalogPathIsNotRead()
    {
        var context = ExtractJava(new InMemoryProjectFileSystem()
            .File("settings.gradle.kts", """
                dependencyResolutionManagement {
                    versionCatalogs {
                        create("libs") {
                            from(files(rootDir + "/catalog/custom.versions.toml"))
                        }
                    }
                }
                """)
            .File("build.gradle.kts", "plugins { alias(libs.plugins.kotlin.jvm) }\n")
            .File("catalog/custom.versions.toml", """
                [versions]
                kotlin = "2.1.20"
                [plugins]
                kotlin-jvm = { id = "org.jetbrains.kotlin.jvm", version.ref = "kotlin" }
                """));

        Assert.DoesNotContain(context.Requirements, r => r.Tool == ToolKind.Kotlin);
        Assert.Contains(context.Diagnostics, d => d.Code == "catalog-path-unresolved");
        Assert.Contains(context.Diagnostics, d => d.Code == "catalog-unavailable");
    }

    [Fact]
    public void MissingCatalogIsReported()
    {
        var context = ExtractJava(new InMemoryProjectFileSystem()
            .File("build.gradle.kts", "plugins { alias(libs.plugins.kotlin.jvm) }\n"));

        Assert.DoesNotContain(context.Requirements, r => r.Tool == ToolKind.Kotlin);
        Assert.Contains(context.Diagnostics, d => d.Code == "catalog-unavailable");
    }

    [Fact]
    public void FrameworkDetectorResolvesCatalogPluginAndLibraryVersions()
    {
        var context = new ProjectContext
        {
            Directory = "/project",
            Fs = new InMemoryProjectFileSystem()
                .File("build.gradle.kts", """
                    plugins {
                        alias(libs.plugins.spring.boot)
                    }
                    dependencies {
                        implementation(libs.javalin)
                    }
                    """)
                .File("gradle/libs.versions.toml", """
                    [versions]
                    springBoot = "3.3.0"
                    javalin = "6.1.0"
                    [plugins]
                    spring-boot = { id = "org.springframework.boot", version.ref = "springBoot" }
                    [libraries]
                    javalin = { group = "io.javalin", name = "javalin", version.ref = "javalin" }
                    """)
        };

        var detected = FrameworkDetector.Detect(context);
        var boot = Assert.Single(detected, f => f.Id == "spring-boot");
        Assert.Equal("3.3.0", boot.Version);
        Assert.Equal("gradle/libs.versions.toml", boot.Provenance.FilePath);
        Assert.Equal(2, boot.Provenance.Line);
        var javalin = Assert.Single(detected, f => f.Id == "javalin");
        Assert.Equal("6.1.0", javalin.Version);
        Assert.Empty(context.Diagnostics);
    }

    [Fact]
    public void FrameworkDetectorResolvesCatalogBundleFramework()
    {
        var context = new ProjectContext
        {
            Directory = "/project",
            Fs = new InMemoryProjectFileSystem()
                .File("build.gradle.kts", "dependencies { implementation(libs.bundles.web) }\n")
                .File("gradle/libs.versions.toml", """
                    [libraries]
                    javalin = "io.javalin:javalin:6.1.0"
                    [bundles]
                    web = ["javalin"]
                    """)
        };

        var found = FrameworkDetector.Detect(context);
        Assert.Equal("6.1.0", Assert.Single(found, f => f.Id == "javalin").Version);
        Assert.Empty(context.Diagnostics);
    }

    [Fact]
    public void FrameworkDetectorDoesNotInventComputedCatalogVersion()
    {
        var context = new ProjectContext
        {
            Directory = "/project",
            Fs = new InMemoryProjectFileSystem()
                .File("build.gradle.kts", "dependencies { implementation(libs.javalin) }\n")
                .File("gradle/libs.versions.toml", """
                    [versions]
                    javalin = { strictly = "6.1.0" }
                    [libraries]
                    javalin = { group = "io.javalin", name = "javalin", version.ref = "javalin" }
                    """)
        };

        var found = FrameworkDetector.Detect(context);
        Assert.Null(Assert.Single(found, f => f.Id == "javalin").Version);
        Assert.Contains(context.Diagnostics, d => d.Code == "catalog-version-unresolved");
    }
}
