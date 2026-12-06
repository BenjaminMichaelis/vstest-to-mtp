namespace VsTestToMtp.Tests.Migration;

using VsTestToMtp.Inventory;
using VsTestToMtp.Migration;
using VsTestToMtp.Tests.Inventory;

/// <summary>
/// What the rules mean for a project, each case evaluated with MSBuild from a small repository so the verdicts come from evaluated
/// properties and package references, not from names. Package versions here are facts about the packages (MSTest 3.11 runs on MTP v1,
/// 4.0.0 on v2); the versions the rules upgrade to are read from <see cref="MigrationRuleSet"/>, so choosing a newer tested version does
/// not touch these tests.
/// </summary>
// MSBuild evaluation blocks threads; running many evaluations in parallel starves the thread pool and is far slower than serial.
[NotInParallel("MSBuildEvaluation")]
public class PreflightScenarioTests
{
    private const string App = "Tests/Tests.csproj";

    // Test applications that run on MTP v2 as they are, apart from enabling the runner.
    private const string MSTest = "MSTest:4.0.2";
    private const string NUnit = "NUnit:4.3.2,NUnit3TestAdapter:6.3.1";
    private const string XUnitV3 = "xunit.v3:4.0.1";
    private const string TUnit = "TUnit:1.45.0";

    private const string XUnitV2 = "Microsoft.NET.Test.Sdk:17.14.1,xunit:2.9.3,xunit.runner.visualstudio:3.1.4";

    // A framework package without a runner does not make a test application by itself; the project says it is one.
    private const string TestProject = "<PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup>";

    private static readonly MigrationRuleSet Rules = MigrationRuleSet.Current;

    [Test]
    [Arguments("MSTest with its runner", "<PropertyGroup><EnableMSTestRunner>true</EnableMSTestRunner><OutputType>Exe</OutputType></PropertyGroup>", MSTest, TestFramework.MSTest)]
    [Arguments("NUnit with its runner", "<PropertyGroup><EnableNUnitRunner>true</EnableNUnitRunner><OutputType>Exe</OutputType></PropertyGroup>", NUnit, TestFramework.NUnit)]
    [Arguments("xunit.v3 4.x, MTP v2 by default", "", XUnitV3, TestFramework.XUnitV3)]
    [Arguments("xunit.v3.mtp-v2", "", "xunit.v3.mtp-v2:3.2.2", TestFramework.XUnitV3)]
    [Arguments("TUnit", "", TUnit, TestFramework.TUnit)]
    public async Task ProjectAlreadyOnMtpV2_IsAlreadyMigrated(string scenario, string body, string packages, TestFramework framework)
    {
        using ScenarioWorkspace workspace = new ScenarioWorkspace().WriteProject(App, body + References(packages));

        ProjectPreflight project = Assess(workspace);

        await Assert.That(project.Readiness).IsEqualTo(MigrationReadiness.AlreadyMigrated).Because(scenario);
        await Assert.That(project.Framework).IsEqualTo(framework);
        await Assert.That(project.PackageChanges).IsEmpty();
        await Assert.That(project.Diagnostics).IsEmpty();
    }

    // The first version of each package that runs on MTP v2 needs no change: the thresholds are inclusive.
    [Test]
    [Arguments("MSTest:4.0.0")]
    [Arguments("MSTest.TestAdapter:4.0.0,MSTest.TestFramework:4.0.0")]
    [Arguments("NUnit:3.0.0,NUnit3TestAdapter:6.0.0")]
    [Arguments("xunit.v3:4.0.0")]
    [Arguments("xunit.v3.mtp-v2:3.2.0")]
    [Arguments("TUnit:0.71.0")]
    [Arguments(MSTest + ",Microsoft.Testing.Extensions.TrxReport:2.0.0")]
    [Arguments(MSTest + ",Microsoft.Testing.Extensions.CodeCoverage:18.1.0")]
    [Arguments(MSTest + ",coverlet.MTP:8.0.0")]
    public async Task FirstVersionOnMtpV2_NeedsNoPackageChange(string packages)
    {
        using ScenarioWorkspace workspace = new ScenarioWorkspace().WriteProject(App, References(packages));

        ProjectPreflight project = Assess(workspace);

        // Eligible or already migrated, depending on whether the runner still has to be enabled; either way nothing to upgrade.
        await Assert.That(project.Readiness).IsNotEqualTo(MigrationReadiness.Blocked);
        await Assert.That(project.PackageChanges).IsEmpty();
        await Assert.That(project.Diagnostics).IsEmpty();
    }

    // The last version of each package that runs on MTP v1 is upgraded within its own family, to the version the rules tested.
    [Test]
    [Arguments("MSTest:3.11.0", "MSTest")]
    [Arguments("NUnit:4.3.2,NUnit3TestAdapter:5.2.0", "NUnit3TestAdapter")]
    [Arguments("TUnit:0.70.7", "TUnit")]
    [Arguments(MSTest + ",Microsoft.Testing.Extensions.TrxReport:1.9.0", "Microsoft.Testing.Extensions.TrxReport")]
    [Arguments(MSTest + ",Microsoft.Testing.Extensions.CodeCoverage:18.0.6", "Microsoft.Testing.Extensions.CodeCoverage")]
    public async Task LastVersionOnMtpV1_IsUpgradedVisiblyInItsFamily(string packages, string upgraded)
    {
        using ScenarioWorkspace workspace = new ScenarioWorkspace().WriteProject(App, References(packages));
        string from = VersionIn(packages, upgraded);

        ProjectPreflight project = Assess(workspace);

        await Assert.That(project.Readiness).IsEqualTo(MigrationReadiness.Eligible);
        await Assert.That(project.Diagnostics).IsEmpty();
        PackageChange change = project.PackageChanges.Single();
        await Assert.That((change.Kind, change.Package, change.FromVersion, change.ToPackage, change.ToVersion))
            .IsEqualTo((PackageChangeKind.Upgrade, upgraded, from, upgraded, Rules.FindPackage(upgraded)!.UpgradeTo!.ToNormalizedString()));
        await Assert.That(change.Reason).Contains($"{upgraded} {from}");

        // An inline version is edited where it is written: on the reference itself.
        int line = workspace.LineOf(App, $"Include=\"{upgraded}\"");
        await Assert.That((change.Reference.Line, change.VersionLocation!.Line)).IsEqualTo((line, line));
    }

    [Test]
    public async Task PackagesVersionedTogether_AreUpgradedTogether()
    {
        using ScenarioWorkspace workspace = new ScenarioWorkspace().WriteProject(App, References("MSTest.TestAdapter:3.6.4,MSTest.TestFramework:3.6.4"));

        ProjectPreflight project = Assess(workspace);

        await Assert.That(project.PackageChanges.Select(c => c.Package)).IsEquivalentTo(["MSTest.TestAdapter", "MSTest.TestFramework"]);
        await Assert.That(project.PackageChanges.Select(c => c.ToVersion).Distinct()).HasSingleItem();
    }

    // The family stays on one version, so a package already past the tested version sets it instead of being left ahead of the rest.
    [Test]
    public async Task PackagesVersionedTogether_MoveToTheFamilysNewestVersion_WhenOneIsAlreadyPastTheTestedOne()
    {
        const string newer = "4.9.0";
        using ScenarioWorkspace workspace = new ScenarioWorkspace().WriteProject(App, References($"MSTest.TestAdapter:3.11.0,MSTest.TestFramework:{newer}"));

        ProjectPreflight project = Assess(workspace);

        PackageChange change = project.PackageChanges.Single();
        await Assert.That((change.Package, change.ToVersion)).IsEqualTo(("MSTest.TestAdapter", newer));
    }

    // MTP's extensions require the platform at their own version, so raising one raises a platform reference that is already on MTP v2 too
    // (otherwise restore fails with a downgrade).
    [Test]
    public async Task PackagesVersionedTogether_RaiseMembersAlreadyOnMtpV2_ThatWouldFallBehind()
    {
        using ScenarioWorkspace workspace = new ScenarioWorkspace().WriteProject(App,
            References(MSTest + ",Microsoft.Testing.Platform:2.0.0,Microsoft.Testing.Extensions.TrxReport:1.9.0"));

        ProjectPreflight project = Assess(workspace);

        string target = Rules.FindPackage("Microsoft.Testing.Extensions.TrxReport")!.UpgradeTo!.ToNormalizedString();
        await Assert.That(project.PackageChanges.Select(c => (c.Package, c.ToVersion)))
            .IsEquivalentTo([("Microsoft.Testing.Extensions.TrxReport", target), ("Microsoft.Testing.Platform", target)]);
        await Assert.That(project.Diagnostics).IsEmpty();
    }

    // Moving to another variant keeps the test framework (and, from 3.2.0, the version): xUnit v3 stays xUnit v3.
    [Test]
    [Arguments("xunit.v3", "3.2.1", "xunit.v3.mtp-v2", true)]
    [Arguments("xunit.v3.mtp-v1", "3.2.2", "xunit.v3.mtp-v2", true)]
    [Arguments("xunit.v3.mtp-off", "4.0.1", "xunit.v3.mtp-v2", true)]
    [Arguments("xunit.v3.core.mtp-off", "4.0.1", "xunit.v3.core.mtp-v2", true)]
    [Arguments("xunit.v3", "3.1.0", "xunit.v3.mtp-v2", false)]
    public async Task XUnitV3NotOnMtpV2_MovesToTheMtpV2VariantOfTheSameXUnitV3(string package, string version, string variant, bool keepsVersion)
    {
        using ScenarioWorkspace workspace = new ScenarioWorkspace().WriteProject(App, References($"{package}:{version}"));

        ProjectPreflight project = Assess(workspace);

        await Assert.That(project.Readiness).IsEqualTo(MigrationReadiness.Eligible);
        await Assert.That(project.Framework).IsEqualTo(TestFramework.XUnitV3);
        PackageChange change = project.PackageChanges.Single();
        string expectedVersion = keepsVersion ? version : Rules.XUnitV3UpgradeTo.ToNormalizedString();
        await Assert.That((change.Kind, change.Package, change.FromVersion, change.ToPackage, change.ToVersion))
            .IsEqualTo((PackageChangeKind.Replace, package, version, variant, expectedVersion));
    }

    // xUnit v3's packages require each other at exactly the same version, so a companion the project references itself moves with it.
    [Test]
    public async Task XUnitV3Companions_MoveWithTheVersion_WhenTheVariantChangeRaisesIt()
    {
        using ScenarioWorkspace workspace = new ScenarioWorkspace().WriteProject(App, References("xunit.v3:3.1.0,xunit.v3.assert:3.1.0,xunit.v3.extensibility.core:3.1.0"));

        ProjectPreflight project = Assess(workspace);

        string target = Rules.XUnitV3UpgradeTo.ToNormalizedString();
        await Assert.That(project.Readiness).IsEqualTo(MigrationReadiness.Eligible);
        await Assert.That(project.PackageChanges.Select(c => (c.Kind, c.Package, c.ToPackage, c.ToVersion))).IsEquivalentTo(
        [
            (PackageChangeKind.Replace, "xunit.v3", "xunit.v3.mtp-v2", target),
            (PackageChangeKind.Upgrade, "xunit.v3.assert", "xunit.v3.assert", target),
            (PackageChangeKind.Upgrade, "xunit.v3.extensibility.core", "xunit.v3.extensibility.core", target),
        ]);
    }

    [Test]
    public async Task XUnitV3Companions_AreLeftAlone_WhenTheVersionStaysTheSame()
    {
        using ScenarioWorkspace workspace = new ScenarioWorkspace().WriteProject(App, References("xunit.v3:3.2.1,xunit.v3.assert:3.2.1"));

        ProjectPreflight project = Assess(workspace);

        await Assert.That(project.PackageChanges.Select(c => c.Package)).IsEquivalentTo(["xunit.v3"]);
    }

    [Test]
    public async Task UnderCentralPackageManagement_AVersionOverrideIsEditedWhereItIsWritten()
    {
        using ScenarioWorkspace workspace = new ScenarioWorkspace()
            .Write("Directory.Packages.props", """
                <Project>
                  <PropertyGroup>
                    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageVersion Include="NUnit" Version="4.3.2" />
                    <PackageVersion Include="NUnit3TestAdapter" Version="6.3.1" />
                  </ItemGroup>
                </Project>
                """)
            .WriteProject(App, """
                  <ItemGroup>
                    <PackageReference Include="NUnit" />
                    <PackageReference Include="NUnit3TestAdapter" VersionOverride="5.2.0" />
                  </ItemGroup>
                """);

        PackageChange change = Assess(workspace).PackageChanges.Single();

        // The override in the project wins over the central PackageVersion, so the project's VersionOverride is what to edit.
        int line = workspace.LineOf(App, "VersionOverride");
        await Assert.That((change.Package, change.FromVersion)).IsEqualTo(("NUnit3TestAdapter", "5.2.0"));
        await Assert.That((change.VersionLocation!.File, change.VersionLocation.Line)).IsEqualTo((App, line));
        await Assert.That(change.Reference.Line).IsEqualTo(line);
    }

    [Test]
    public async Task XUnitV2_IsBlocked_AndNeverPlannedOntoV3()
    {
        using ScenarioWorkspace workspace = new ScenarioWorkspace().WriteProject(App, References(XUnitV2));

        ProjectPreflight project = Assess(workspace);

        await Assert.That(project.Readiness).IsEqualTo(MigrationReadiness.Blocked);
        await Assert.That(Codes(project)).IsEquivalentTo([PreflightCode.XUnitV2NotSupported]);
        await Assert.That(project.PackageChanges).IsEmpty();
    }

    // Each NUnit 2 package is reported once, as the framework migration it needs; a missing NUnit 3 adapter is no separate problem.
    [Test]
    [Arguments("NUnit:2.6.4,NUnitTestAdapter:2.3.0", 2)]
    [Arguments("NUnit:2.6.4", 1)]
    public async Task NUnit2_IsBlocked_NotMigratedToNUnit3(string packages, int nunit2Packages)
    {
        using ScenarioWorkspace workspace = new ScenarioWorkspace().WriteProject(App, TestProject + References(packages));

        ProjectPreflight project = Assess(workspace);

        await Assert.That(project.Readiness).IsEqualTo(MigrationReadiness.Blocked);
        await Assert.That(project.PackageChanges).IsEmpty();
        await Assert.That(Codes(project)).IsEquivalentTo(Enumerable.Repeat(PreflightCode.UnsupportedTestFramework, nunit2Packages));
    }

    // The adapter belongs to the framework's own family, so a project without one gets it added next to the framework package.
    [Test]
    public async Task NUnitWithoutItsAdapter_GetsTheAdapterAdded()
    {
        using ScenarioWorkspace workspace = new ScenarioWorkspace().WriteProject(App, TestProject + References("NUnit:4.3.2"));

        ProjectPreflight project = Assess(workspace);

        await Assert.That(project.Readiness).IsEqualTo(MigrationReadiness.Eligible);
        await Assert.That(project.Diagnostics).IsEmpty();
        PackageChange change = project.PackageChanges.Single();
        await Assert.That((change.Kind, change.Package, change.FromVersion, change.ToPackage, change.ToVersion))
            .IsEqualTo((PackageChangeKind.Add, "NUnit3TestAdapter", (string?)null, "NUnit3TestAdapter", Rules.FindPackage("NUnit3TestAdapter")!.UpgradeTo!.ToNormalizedString()));
        await Assert.That(change.Reference).IsEqualTo(new SourceLocation(App, workspace.LineOf(App, "Include=\"NUnit\""), 5));
        await Assert.That(change.VersionLocation).IsNull();
    }

    [Test]
    public async Task UnderCentralPackageManagement_AnAddedAdapterNeedsACentralVersionToo()
    {
        using ScenarioWorkspace workspace = new ScenarioWorkspace()
            .Write("Directory.Packages.props", """
                <Project>
                  <PropertyGroup>
                    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageVersion Include="NUnit" Version="4.3.2" />
                  </ItemGroup>
                </Project>
                """)
            .WriteProject(App, TestProject + ScenarioWorkspace.PackageReferences(new PackageRef("NUnit")));

        PackageChange change = Assess(workspace).PackageChanges.Single();

        await Assert.That(change.Kind).IsEqualTo(PackageChangeKind.Add);
        await Assert.That(change.VersionLocation).IsEqualTo(SourceLocation.OfFile("Directory.Packages.props"));
    }

    // A shared Directory.Packages.props often declares the adapter already; a second PackageVersion would be NU1506, so the existing one
    // is reused: kept when it runs on MTP v2, raised otherwise.
    [Test]
    [Arguments("5.0.0", false)]
    [Arguments("6.0.0", true)]
    public async Task UnderCentralPackageManagement_AnAddedAdapterReusesItsExistingCentralVersion(string declared, bool keeps)
    {
        using ScenarioWorkspace workspace = new ScenarioWorkspace()
            .Write("Directory.Packages.props", $$"""
                <Project>
                  <PropertyGroup>
                    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageVersion Include="NUnit" Version="4.3.2" />
                    <PackageVersion Include="NUnit3TestAdapter" Version="{{declared}}" />
                  </ItemGroup>
                </Project>
                """)
            .WriteProject(App, TestProject + ScenarioWorkspace.PackageReferences(new PackageRef("NUnit")));

        ProjectPreflight project = Assess(workspace);

        await Assert.That(project.Readiness).IsEqualTo(MigrationReadiness.Eligible);
        PackageChange change = project.PackageChanges.Single();
        await Assert.That((change.Kind, change.Package, change.FromVersion)).IsEqualTo((PackageChangeKind.Add, "NUnit3TestAdapter", (string?)declared));
        await Assert.That(change.ToVersion).IsEqualTo(keeps ? declared : Rules.FindPackage("NUnit3TestAdapter")!.UpgradeTo!.ToNormalizedString());
        await Assert.That((change.VersionLocation!.File, change.VersionLocation.Line))
            .IsEqualTo(("Directory.Packages.props", workspace.LineOf("Directory.Packages.props", "Include=\"NUnit3TestAdapter\"")));
    }

    // Under Central Package Management a PackageReference may not carry a Version (NU1008), whatever the sibling's own version source is:
    // the added adapter needs a PackageVersion in the file that holds the project's other central versions.
    [Test]
    public async Task UnderCentralPackageManagement_AnAddedAdapterNextToAVersionOverride_NeedsACentralVersionToo()
    {
        using ScenarioWorkspace workspace = new ScenarioWorkspace()
            .Write("Directory.Packages.props", """
                <Project>
                  <PropertyGroup>
                    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageVersion Include="Microsoft.Testing.Extensions.TrxReport" Version="2.5.1" />
                  </ItemGroup>
                </Project>
                """)
            .WriteProject(App, TestProject + """
                  <ItemGroup>
                    <PackageReference Include="MSTest.TestFramework" VersionOverride="4.0.2" />
                    <PackageReference Include="Microsoft.Testing.Extensions.TrxReport" />
                  </ItemGroup>
                """);

        PackageChange change = Assess(workspace).PackageChanges.Single();

        await Assert.That((change.Kind, change.Package)).IsEqualTo((PackageChangeKind.Add, "MSTest.TestAdapter"));
        await Assert.That(change.VersionLocation).IsEqualTo(SourceLocation.OfFile("Directory.Packages.props"));
    }

    // With nowhere known to put the central version, the addition is not planned (an inline version would fail restore with NU1008).
    [Test]
    public async Task UnderCentralPackageManagement_AnAddedAdapterWithNoCentralVersionToPutBesideIt_IsBlockedInstead()
    {
        using ScenarioWorkspace workspace = new ScenarioWorkspace()
            .Write("Directory.Packages.props", """
                <Project>
                  <PropertyGroup>
                    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
                  </PropertyGroup>
                </Project>
                """)
            .WriteProject(App, TestProject + """
                  <ItemGroup>
                    <PackageReference Include="MSTest.TestFramework" VersionOverride="4.0.2" />
                  </ItemGroup>
                """);

        ProjectPreflight project = Assess(workspace);

        await Assert.That(project.Readiness).IsEqualTo(MigrationReadiness.Blocked);
        await Assert.That(project.PackageChanges).IsEmpty();
        await Assert.That(Codes(project)).Contains(PreflightCode.MissingRunnerPackage);
    }

    [Test]
    public async Task NUnitWhereAddingTheAdapterWouldChangeHowTestsRun_IsBlockedInstead()
    {
        using ScenarioWorkspace workspace = new ScenarioWorkspace().WriteProject(App, TestProject + References("NUnit:4.3.2,NUnit.Console:3.18.3"));

        ProjectPreflight project = Assess(workspace);

        await Assert.That(project.Readiness).IsEqualTo(MigrationReadiness.Blocked);
        await Assert.That(project.PackageChanges).IsEmpty();
        await Assert.That(Codes(project)).Contains(PreflightCode.MissingRunnerPackage);
    }

    [Test]
    [Arguments("MSTest.TestFramework:4.0.2", "4.0.2")]
    [Arguments("MSTest.TestFramework:3.6.4", null)]
    public async Task MSTestFrameworkWithoutItsAdapter_GetsTheAdapterAtTheFrameworksVersion_OrTheTestedOne(string packages, string? version)
    {
        using ScenarioWorkspace workspace = new ScenarioWorkspace()
            .WriteProject(App, TestProject + References(packages));

        ProjectPreflight project = Assess(workspace);

        PackageChange adapter = project.PackageChanges.Single(c => c.Kind == PackageChangeKind.Add);
        await Assert.That(project.Readiness).IsEqualTo(MigrationReadiness.Eligible);
        await Assert.That((adapter.Package, adapter.ToVersion))
            .IsEqualTo(("MSTest.TestAdapter", version ?? Rules.FindPackage("MSTest.TestAdapter")!.UpgradeTo!.ToNormalizedString()));

        // Below 4.0 the framework package is upgraded to the same version the adapter is added at, so the two stay together.
        await Assert.That(project.PackageChanges.Select(c => c.ToVersion).Distinct()).HasSingleItem();
    }

    [Test]
    public async Task SeveralTestFrameworks_AreBlocked()
    {
        using ScenarioWorkspace workspace = new ScenarioWorkspace().WriteProject(App, References($"{MSTest},{NUnit}"));

        ProjectPreflight project = Assess(workspace);

        await Assert.That(project.Readiness).IsEqualTo(MigrationReadiness.Blocked);
        await Assert.That(project.Framework).IsNull();
        await Assert.That(Codes(project)).IsEquivalentTo([PreflightCode.MultipleTestFrameworks]);
    }

    [Test]
    public async Task ProductionProjectWithATestLibraryDependency_IsNotATestApplication()
    {
        using ScenarioWorkspace workspace = new ScenarioWorkspace().WriteProject(App, References("MSTest.TestFramework:3.6.4"));

        ProjectPreflight project = Assess(workspace);

        await Assert.That(project.Readiness).IsEqualTo(MigrationReadiness.NotATestApplication);
        await Assert.That(project.PackageChanges).IsEmpty();
        await Assert.That(project.Diagnostics).IsEmpty();
    }

    [Test]
    [Arguments("net6.0", MSTest, TestFramework.MSTest)]
    [Arguments("net7.0", MSTest, TestFramework.MSTest)]
    [Arguments("netcoreapp3.1", NUnit, TestFramework.NUnit)]
    [Arguments("net461", MSTest, TestFramework.MSTest)]
    [Arguments("net462", XUnitV3, TestFramework.XUnitV3)]
    [Arguments("netstandard2.0", TUnit, TestFramework.TUnit)]
    public async Task UnsupportedTargetFramework_IsBlocked_NeverRetargeted(string targetFramework, string packages, TestFramework framework)
    {
        using ScenarioWorkspace workspace = new ScenarioWorkspace()
            .WriteProject(App, "<PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup>" + References(packages), [targetFramework]);

        ProjectPreflight project = Assess(workspace);

        await Assert.That(project.Framework).IsEqualTo(framework);
        await Assert.That(project.Readiness).IsEqualTo(MigrationReadiness.Blocked);
        PreflightDiagnostic diagnostic = project.Diagnostics.Single();
        await Assert.That(diagnostic.Code).IsEqualTo(PreflightCode.UnsupportedTargetFramework);
        await Assert.That(diagnostic.Message).Contains(targetFramework);
        await Assert.That(diagnostic.Location!.Line).IsEqualTo(workspace.LineOf(App, "<TargetFramework>"));
    }

    [Test]
    [Arguments("net8.0", MSTest)]
    [Arguments("net10.0", MSTest)]
    [Arguments("net462", MSTest)]
    [Arguments("net48", NUnit)]
    [Arguments("net472", XUnitV3)]
    public async Task SupportedTargetFramework_Passes(string targetFramework, string packages)
    {
        using ScenarioWorkspace workspace = new ScenarioWorkspace().WriteProject(App, References(packages), [targetFramework]);

        await Assert.That(Assess(workspace).Diagnostics).IsEmpty();
    }

    [Test]
    public async Task MultiTargeting_BlocksOnTheUnsupportedTargetFrameworkOnly()
    {
        using ScenarioWorkspace workspace = new ScenarioWorkspace().WriteProject(App, References(MSTest), ["net8.0", "net7.0"]);

        PreflightDiagnostic diagnostic = Assess(workspace).Diagnostics.Single();

        await Assert.That(diagnostic.Code).IsEqualTo(PreflightCode.UnsupportedTargetFramework);
        await Assert.That(diagnostic.Message).Contains("targets net7.0");
        await Assert.That(diagnostic.Location!.Line).IsEqualTo(workspace.LineOf(App, "<TargetFrameworks>"));
    }

    [Test]
    [Arguments("<GenerateProgramFile>false</GenerateProgramFile>", "GenerateProgramFile")]
    [Arguments("<GenerateTestingPlatformEntryPoint>false</GenerateTestingPlatformEntryPoint>", "GenerateTestingPlatformEntryPoint")]
    [Arguments("<StartupObject>Tests.Program</StartupObject>", "StartupObject")]
    public async Task CustomEntryPoint_BlocksAProjectThatStillHasToMove(string property, string name)
    {
        using ScenarioWorkspace workspace = new ScenarioWorkspace().WriteProject(App, $"<PropertyGroup>{property}</PropertyGroup>" + References(MSTest));

        ProjectPreflight project = Assess(workspace);

        await Assert.That(project.Readiness).IsEqualTo(MigrationReadiness.Blocked);
        PreflightDiagnostic diagnostic = project.Diagnostics.Single();
        await Assert.That(diagnostic.Code).IsEqualTo(PreflightCode.CustomEntryPoint);
        await Assert.That(diagnostic.Message).Contains(name);
        await Assert.That(diagnostic.Location!.Line).IsEqualTo(workspace.LineOf(App, name));
    }

    [Test]
    public async Task CustomEntryPoint_OfAProjectAlreadyOnMtpV2_IsLeftAlone()
    {
        using ScenarioWorkspace workspace = new ScenarioWorkspace().WriteProject(App,
            "<PropertyGroup><EnableMSTestRunner>true</EnableMSTestRunner><GenerateTestingPlatformEntryPoint>false</GenerateTestingPlatformEntryPoint></PropertyGroup>"
            + References(MSTest));

        await Assert.That(Assess(workspace).Readiness).IsEqualTo(MigrationReadiness.AlreadyMigrated);
    }

    [Test]
    public async Task UnresolvedCondition_OnATestApplication_Blocks()
    {
        // UseTrx is never set, so whether the extension (and its MTP version) is part of the project depends on how the build is invoked.
        using ScenarioWorkspace workspace = new ScenarioWorkspace().WriteProject(App, References(MSTest) + """
              <ItemGroup Condition="'$(UseTrx)' == 'true'">
                <PackageReference Include="Microsoft.Testing.Extensions.TrxReport" Version="1.9.0" />
              </ItemGroup>
            """);

        ProjectPreflight project = Assess(workspace);

        await Assert.That(project.Readiness).IsEqualTo(MigrationReadiness.Blocked);
        PreflightDiagnostic diagnostic = project.Diagnostics.Single();
        await Assert.That((diagnostic.Code, diagnostic.Severity)).IsEqualTo((PreflightCode.UnresolvedProjectState, BlockerSeverity.Error));
        await Assert.That(diagnostic.Message).Contains(nameof(BlockerCode.ConditionDependsOnUnsetProperty));
        await Assert.That(diagnostic.Location!.Line).IsEqualTo(workspace.LineOf(App, "Microsoft.Testing.Extensions.TrxReport"));
    }

    [Test]
    public async Task TargetFrameworksThatClassifyDifferently_Block()
    {
        using ScenarioWorkspace workspace = new ScenarioWorkspace().WriteProject(App,
            "<PropertyGroup Condition=\"'$(TargetFramework)' == 'net8.0'\"><IsTestProject>false</IsTestProject></PropertyGroup>" + References(MSTest),
            ["net10.0", "net8.0"]);

        ProjectPreflight project = Assess(workspace);

        await Assert.That(project.Readiness).IsEqualTo(MigrationReadiness.Blocked);
        await Assert.That(project.Diagnostics.Single().Message).Contains(nameof(BlockerCode.TargetFrameworkClassificationDiffers));
    }

    [Test]
    [Arguments("4.*")]
    [Arguments("(3.0.0,)")]
    public async Task VersionOnlyAFeedCanResolve_Blocks(string version)
    {
        using ScenarioWorkspace workspace = new ScenarioWorkspace().WriteProject(App, ScenarioWorkspace.PackageReferences(new PackageRef("MSTest", version)));

        ProjectPreflight project = Assess(workspace);

        await Assert.That(project.Readiness).IsEqualTo(MigrationReadiness.Blocked);
        await Assert.That(Codes(project)).IsEquivalentTo([PreflightCode.UnresolvableVersion]);
    }

    [Test]
    [Arguments("coverlet.collector:6.0.4")]
    [Arguments("coverlet.msbuild:6.0.4")]
    public async Task VsTestOnlyPackage_IsReportedWithoutBlocking(string package)
    {
        using ScenarioWorkspace workspace = new ScenarioWorkspace().WriteProject(App, References($"{MSTest},{package}"));

        ProjectPreflight project = Assess(workspace);

        await Assert.That(project.Readiness).IsEqualTo(MigrationReadiness.Eligible);
        PreflightDiagnostic diagnostic = project.Diagnostics.Single();
        await Assert.That((diagnostic.Code, diagnostic.Severity)).IsEqualTo((PreflightCode.VsTestOnlyPackage, BlockerSeverity.Warning));
        await Assert.That(diagnostic.Location!.Line).IsEqualTo(workspace.LineOf(App, package.Split(':')[0]));
    }

    [Test]
    public async Task MixedRunConfiguration_IsReported_ButEachProjectKeepsItsOwnVerdict()
    {
        using ScenarioWorkspace workspace = new ScenarioWorkspace()
            .WriteProject("MSTests/MSTests.csproj", References(MSTest))
            .WriteProject("XUnit2Tests/XUnit2Tests.csproj", References(XUnitV2))
            .WriteSlnx("All.slnx", "MSTests/MSTests.csproj", "XUnit2Tests/XUnit2Tests.csproj");

        PreflightResult result = CompatibilityPreflight.Assess(workspace.Inventory("All.slnx"));

        await Assert.That(result.Projects.Select(p => (p.Path, p.Readiness))).IsEquivalentTo(
            [("MSTests/MSTests.csproj", MigrationReadiness.Eligible), ("XUnit2Tests/XUnit2Tests.csproj", MigrationReadiness.Blocked)]);
        PreflightDiagnostic mixed = result.Diagnostics.Single(d => d.Code == PreflightCode.MixedTestRunners);
        await Assert.That((mixed.Project, mixed.Severity, mixed.Location)).IsEqualTo(((string?)null, BlockerSeverity.Error, SourceLocation.OfFile("global.json")));
        await Assert.That(mixed.RelatedLocations).IsEquivalentTo([SourceLocation.OfFile("XUnit2Tests/XUnit2Tests.csproj")]);
        await Assert.That(result.CanMigrate).IsFalse();
    }

    [Test]
    public async Task RunConfigurationThatStaysOnVSTest_IsNotMixed()
    {
        using ScenarioWorkspace workspace = new ScenarioWorkspace()
            .WriteProject("Lib/Lib.csproj")
            .WriteProject("XUnit2Tests/XUnit2Tests.csproj", References(XUnitV2))
            .WriteSlnx("All.slnx", "Lib/Lib.csproj", "XUnit2Tests/XUnit2Tests.csproj");

        PreflightResult result = CompatibilityPreflight.Assess(workspace.Inventory("All.slnx"));

        await Assert.That(result.Diagnostics.Select(d => d.Code)).IsEquivalentTo([PreflightCode.XUnitV2NotSupported]);
    }

    [Test]
    public async Task UnresolvedSelection_Blocks()
    {
        using ScenarioWorkspace workspace = new();

        PreflightResult result = CompatibilityPreflight.Assess(workspace.Inventory("Missing.slnx"));

        await Assert.That(result.Projects).IsEmpty();
        await Assert.That(result.Diagnostics.Select(d => d.Code)).IsEquivalentTo([PreflightCode.UnresolvedSelection]);
        await Assert.That(result.CanMigrate).IsFalse();
    }

    /// <summary>Package references from <c>Name:Version,Name:Version</c>.</summary>
    internal static string References(string packages) => ScenarioWorkspace.PackageReferences(
        [.. packages.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split(':')).Select(p => new PackageRef(p[0], p[1]))]);

    private static string VersionIn(string packages, string package) =>
        packages.Split(',').Select(p => p.Split(':')).Single(p => p[0] == package)[1];

    // A Directory.Packages.props above the repository root is shared with whatever else lives there, so it is never edited.
    [Test]
    public async Task VersionDeclaredAboveTheRepositoryRoot_IsNotEdited()
    {
        const string project = "repo/" + App;
        using ScenarioWorkspace workspace = new ScenarioWorkspace()
            .Write("Directory.Packages.props", """
                <Project>
                  <PropertyGroup>
                    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageVersion Include="NUnit" Version="4.3.2" />
                    <PackageVersion Include="NUnit3TestAdapter" Version="5.0.0" />
                  </ItemGroup>
                </Project>
                """)
            .WriteProject(project, TestProject + ScenarioWorkspace.PackageReferences(new PackageRef("NUnit"), new PackageRef("NUnit3TestAdapter")));

        InventoryResult inventory = InventoryBuilder.Build(workspace.PathOf(project), new InventoryOptions(workspace.PathOf("repo")));
        ProjectPreflight preflight = CompatibilityPreflight.Assess(inventory).Projects.Single();

        await Assert.That(preflight.Readiness).IsEqualTo(MigrationReadiness.Blocked);
        await Assert.That(preflight.PackageChanges).IsEmpty();
        PreflightDiagnostic diagnostic = preflight.Diagnostics.Single(d => d.Code == PreflightCode.PackageNotInRepository);
        await Assert.That(diagnostic.Location!.File).IsEqualTo(workspace.PathOf("Directory.Packages.props").Replace('\\', '/'));
    }

    // A version written as a property is changed where the property is set, so every reference that shares it moves with it.
    [Test]
    public async Task VersionFromAProperty_IsEditedWhereThePropertyIsSet()
    {
        using ScenarioWorkspace workspace = new ScenarioWorkspace()
            .Write("Directory.Build.props", """
                <Project>
                  <PropertyGroup>
                    <NUnitAdapterVersion>5.2.0</NUnitAdapterVersion>
                    <AdapterVersion>$(NUnitAdapterVersion)</AdapterVersion>
                  </PropertyGroup>
                </Project>
                """)
            .WriteProject(App, ScenarioWorkspace.PackageReferences(new PackageRef("NUnit", "4.3.2"), new PackageRef("NUnit3TestAdapter", "$(AdapterVersion)")));

        ProjectPreflight project = Assess(workspace);

        PackageChange change = project.PackageChanges.Single();
        await Assert.That((change.Package, change.FromVersion)).IsEqualTo(("NUnit3TestAdapter", "5.2.0"));
        await Assert.That((change.VersionLocation!.File, change.VersionLocation.Line))
            .IsEqualTo(("Directory.Build.props", workspace.LineOf("Directory.Build.props", "<NUnitAdapterVersion>")));
    }

    // An expression has no single value to change, and rewriting it with a literal would undo whatever it computes.
    [Test]
    public async Task VersionFromAnExpression_IsBlocked_NotRewritten()
    {
        using ScenarioWorkspace workspace = new ScenarioWorkspace()
            .Write("Directory.Build.props", """
                <Project>
                  <PropertyGroup>
                    <AdapterMajor>5</AdapterMajor>
                  </PropertyGroup>
                </Project>
                """)
            .WriteProject(App, ScenarioWorkspace.PackageReferences(new PackageRef("NUnit", "4.3.2"), new PackageRef("NUnit3TestAdapter", "$(AdapterMajor).2.0")));

        ProjectPreflight project = Assess(workspace);

        await Assert.That(project.Readiness).IsEqualTo(MigrationReadiness.Blocked);
        await Assert.That(project.PackageChanges).IsEmpty();
        await Assert.That(Codes(project)).Contains(PreflightCode.ComputedVersion);
    }

    // A central version is read by every project that references the package, so changing it for one changes the others too.
    [Test]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task ChangingACentralVersionOtherProjectsRead_IsReported_UnlessTheyMakeTheSameChange(bool otherIsTestApplication, bool reported)
    {
        using ScenarioWorkspace workspace = new ScenarioWorkspace()
            .Write("Directory.Packages.props", """
                <Project>
                  <PropertyGroup>
                    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageVersion Include="NUnit" Version="4.3.2" />
                    <PackageVersion Include="NUnit3TestAdapter" Version="5.2.0" />
                  </ItemGroup>
                </Project>
                """)
            .WriteProject(App, ScenarioWorkspace.PackageReferences(new PackageRef("NUnit"), new PackageRef("NUnit3TestAdapter")))
            .WriteProject("Other/Other.csproj",
                $"<PropertyGroup><IsTestProject>{otherIsTestApplication.ToString().ToLowerInvariant()}</IsTestProject></PropertyGroup>"
                + ScenarioWorkspace.PackageReferences(new PackageRef("NUnit"), new PackageRef("NUnit3TestAdapter")))
            .WriteSlnx("All.slnx", App, "Other/Other.csproj");

        PreflightResult result = CompatibilityPreflight.Assess(workspace.Inventory("All.slnx"));

        PreflightDiagnostic[] shared = [.. result.Diagnostics.Where(d => d.Code == PreflightCode.SharedVersionChanged)];
        await Assert.That(shared.Length).IsEqualTo(reported ? 1 : 0);
        if (reported)
        {
            await Assert.That(shared[0].Severity).IsEqualTo(BlockerSeverity.Warning);
            await Assert.That(shared[0].Message).Contains("Other/Other.csproj");
        }
    }

    private static ProjectPreflight Assess(ScenarioWorkspace workspace) => CompatibilityPreflight.Assess(workspace.Inventory(App)).Projects.Single();

    private static IEnumerable<PreflightCode> Codes(ProjectPreflight project) => project.Diagnostics.Select(d => d.Code);
}
