using OpenIMG.Application.Analysis;
using OpenIMG.Application.Configuration;
using OpenIMG.Application.Prompts;
using OpenIMG.Core.Enums;
using OpenIMG.Core.Models;
using Xunit;

namespace OpenIMG.Tests;

[Trait("Category", TestCategories.Calibration)]
public class Phase4C1CompactionTests
{
    private readonly LocalPromptCompactor _compactor = new();
    private readonly LocalToFurnitureAnalysisAdapter _adapter = new();

    [Fact]
    public void Compaction_RepeatedStructuralRegions_CompactIntoDeterministicAssemblies()
    {
        var contract = new LocalFurnitureContract
        {
            FurnitureBounds = new NormalizedRectangle(0.1, 0.1, 0.8, 0.8),
            StructuralRegions = new List<LocalStructuralRegion>
            {
                new() { Id = "hdiv_01", RegionType = StructuralRegionType.HorizontalDivision, Region = new NormalizedRectangle(0.1, 0.3, 0.8, 0.05), Confidence = 0.9 },
                new() { Id = "hdiv_02", RegionType = StructuralRegionType.HorizontalDivision, Region = new NormalizedRectangle(0.1, 0.5, 0.8, 0.05), Confidence = 0.88 },
                new() { Id = "hdiv_03", RegionType = StructuralRegionType.HorizontalDivision, Region = new NormalizedRectangle(0.1, 0.7, 0.8, 0.05), Confidence = 0.92 }
            }
        };

        var adapted = _adapter.Adapt(contract);
        var report = _compactor.Compact(contract, adapted);

        Assert.NotNull(report);
        var hAsm = report.Assemblies.FirstOrDefault(a => a.AssemblyId == "assembly_h_divisions");
        Assert.NotNull(hAsm);
        Assert.Equal("horizontal_division_group", hAsm.AssemblyType);
        Assert.Equal(3, hAsm.MemberCount);
        Assert.Equal("parallel_horizontal_divisions", hAsm.StructuralPattern);
        Assert.Equal("horizontal", hAsm.Orientation);
    }

    [Fact]
    public void Compaction_RepeatedHardwareCandidates_CompactWithoutChangingCountMetadata()
    {
        var contract = new LocalFurnitureContract
        {
            FurnitureBounds = new NormalizedRectangle(0.1, 0.1, 0.8, 0.8),
            HardwareCandidates = new List<HardwareCandidate>
            {
                new() { Id = "hw_01", Region = new NormalizedRectangle(0.3, 0.2, 0.1, 0.03), Confidence = 0.85 },
                new() { Id = "hw_02", Region = new NormalizedRectangle(0.3, 0.4, 0.1, 0.03), Confidence = 0.86 },
                new() { Id = "hw_03", Region = new NormalizedRectangle(0.3, 0.6, 0.1, 0.03), Confidence = 0.84 },
                new() { Id = "hw_04", Region = new NormalizedRectangle(0.6, 0.2, 0.1, 0.03), Confidence = 0.87 },
                new() { Id = "hw_05", Region = new NormalizedRectangle(0.6, 0.4, 0.1, 0.03), Confidence = 0.85 },
                new() { Id = "hw_06", Region = new NormalizedRectangle(0.6, 0.6, 0.1, 0.03), Confidence = 0.88 },
                new() { Id = "hw_07", Region = new NormalizedRectangle(0.3, 0.8, 0.1, 0.03), Confidence = 0.83 },
                new() { Id = "hw_08", Region = new NormalizedRectangle(0.6, 0.8, 0.1, 0.03), Confidence = 0.85 }
            }
        };

        var adapted = _adapter.Adapt(contract);
        var report = _compactor.Compact(contract, adapted);

        var hwAsm = report.Assemblies.FirstOrDefault(a => a.AssemblyId == "assembly_hardware_candidates");
        Assert.NotNull(hwAsm);
        Assert.Equal(8, hwAsm.MemberCount);
        Assert.Equal("hardware_candidate_group", hwAsm.AssemblyType);
        Assert.Contains("Preserve the set of 8 observed elongated hardware candidates", hwAsm.Summary);
        Assert.Contains("Keep their count, approximate positions, orientations, spacing, and metallic appearance unchanged", hwAsm.Summary);
    }

    [Fact]
    public void Compaction_RawRegionIds_RemainTraceable()
    {
        var memberIds = new[] { "region_07", "region_08", "region_09", "region_10" };
        var contract = new LocalFurnitureContract
        {
            StructuralRegions = memberIds.Select((id, i) => new LocalStructuralRegion
            {
                Id = id,
                RegionType = StructuralRegionType.VerticalDivision,
                Region = new NormalizedRectangle(0.2 + (i * 0.15), 0.1, 0.05, 0.8),
                Confidence = 0.9
            }).ToList()
        };

        var adapted = _adapter.Adapt(contract);
        var report = _compactor.Compact(contract, adapted);

        var vAsm = report.Assemblies.FirstOrDefault(a => a.AssemblyId == "assembly_v_divisions");
        Assert.NotNull(vAsm);
        Assert.Equal(4, vAsm.MemberCount);
        foreach (var id in memberIds)
        {
            Assert.Contains(id, vAsm.MemberRegionIds);
        }

        var prompt = PromptCompiler.BuildRestorationPrompt(
            adapted,
            attemptNumber: 1,
            options: new OpenImgOptions { RestorationProfile = "HighQualityConservative" },
            assemblies: report.Assemblies);

        Assert.Contains("region_07", prompt);
        Assert.Contains("region_08", prompt);
        Assert.Contains("region_09", prompt);
        Assert.Contains("region_10", prompt);
    }

    [Fact]
    public void Compaction_CriticalUniqueRegions_AreNeverDiscarded()
    {
        var contract = new LocalFurnitureContract
        {
            StructuralRegions = new List<LocalStructuralRegion>
            {
                // Two horizontal divisions (will compact)
                new() { Id = "hdiv_01", RegionType = StructuralRegionType.HorizontalDivision, Region = new NormalizedRectangle(0.1, 0.3, 0.8, 0.05) },
                new() { Id = "hdiv_02", RegionType = StructuralRegionType.HorizontalDivision, Region = new NormalizedRectangle(0.1, 0.6, 0.8, 0.05) },
                // One unique drawer (must NOT be discarded)
                new() { Id = "unique_drawer_single", RegionType = StructuralRegionType.DrawerLikeRegion, Region = new NormalizedRectangle(0.2, 0.7, 0.6, 0.2) }
            },
            HardwareCandidates = new List<HardwareCandidate>
            {
                // One unique hardware candidate (must NOT be discarded)
                new() { Id = "unique_pull_center", Region = new NormalizedRectangle(0.5, 0.78, 0.08, 0.03) }
            }
        };

        var adapted = _adapter.Adapt(contract);
        var report = _compactor.Compact(contract, adapted);

        Assert.Contains("unique_drawer_single", report.IndividualCriticalRegionIds);
        Assert.Contains("unique_pull_center", report.IndividualCriticalRegionIds);

        var prompt = PromptCompiler.BuildRestorationPrompt(
            adapted,
            attemptNumber: 1,
            options: new OpenImgOptions { RestorationProfile = "HighQualityConservative" },
            assemblies: report.Assemblies);

        Assert.Contains("unique_drawer_single", prompt);
        Assert.Contains("unique_pull_center", prompt);
    }

    [Fact]
    public void Compaction_DoesNotInventSemantics()
    {
        var contract = new LocalFurnitureContract
        {
            StructuralRegions = new List<LocalStructuralRegion>
            {
                new() { Id = "panel_01", RegionType = StructuralRegionType.StructuralPanelCandidate, Region = new NormalizedRectangle(0.1, 0.1, 0.4, 0.8) },
                new() { Id = "panel_02", RegionType = StructuralRegionType.StructuralPanelCandidate, Region = new NormalizedRectangle(0.5, 0.1, 0.4, 0.8) }
            },
            HardwareCandidates = new List<HardwareCandidate>
            {
                new() { Id = "hw_01", Region = new NormalizedRectangle(0.45, 0.4, 0.02, 0.1) },
                new() { Id = "hw_02", Region = new NormalizedRectangle(0.55, 0.4, 0.02, 0.1) }
            }
        };

        var adapted = _adapter.Adapt(contract);
        var report = _compactor.Compact(contract, adapted);

        foreach (var asm in report.Assemblies)
        {
            Assert.DoesNotContain("hinge", asm.AssemblyType, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("cabinet door", asm.Summary, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("luxury", asm.Summary, StringComparison.OrdinalIgnoreCase);
            Assert.Matches("^(structural_assembly|repeated_panel_group|drawer_stack_group|hardware_candidate_group|horizontal_division_group|vertical_division_group)$", asm.AssemblyType);
        }
    }

    [Fact]
    public void Compaction_HighQualityConservativeDirectives_RemainPresent()
    {
        var contract = new LocalFurnitureContract();
        var adapted = _adapter.Adapt(contract);
        var report = _compactor.Compact(contract, adapted);

        var prompt = PromptCompiler.BuildRestorationPrompt(
            adapted,
            attemptNumber: 1,
            options: new OpenImgOptions { RestorationProfile = "HighQualityConservative" },
            assemblies: report.Assemblies);

        Assert.Contains("RESTORATION PROFILE: HighQualityConservative", prompt);
        Assert.Contains("OPERATING PRINCIPLE: Aggressive photographic restoration. Conservative physical interpretation. Zero furniture redesign.", prompt);
        Assert.Contains("STRONG PHOTOGRAPHIC QUALITY IMPROVEMENTS REQUIRED:", prompt);
        Assert.Contains("ABSOLUTE STRUCTURAL FIDELITY (ZERO FURNITURE REDESIGN):", prompt);
        Assert.Contains("SUMMARY: Same furniture, much better photograph.", prompt);
        Assert.Contains("Do NOT alter panel divisions, cabinet dimensions, or geometry.", prompt);
    }

    [Fact]
    public void Compaction_ReducesCal04StylePromptRedundancy()
    {
        // Simulate a contract with 47 raw regions (similar to CAL04)
        var structuralRegions = new List<LocalStructuralRegion>();
        for (int i = 0; i < 20; i++)
        {
            structuralRegions.Add(new LocalStructuralRegion
            {
                Id = $"div_{i:D2}",
                RegionType = (i % 2 == 0) ? StructuralRegionType.HorizontalDivision : StructuralRegionType.VerticalDivision,
                Region = new NormalizedRectangle(0.1 + ((i % 5) * 0.15), 0.1 + ((i / 5) * 0.2), 0.1, 0.15),
                Confidence = 0.88
            });
        }
        for (int i = 0; i < 15; i++)
        {
            structuralRegions.Add(new LocalStructuralRegion
            {
                Id = $"panel_{i:D2}",
                RegionType = StructuralRegionType.StructuralPanelCandidate,
                Region = new NormalizedRectangle(0.15 + ((i % 5) * 0.15), 0.15 + ((i / 5) * 0.25), 0.12, 0.2),
                Confidence = 0.85
            });
        }

        var hardwareCandidates = new List<HardwareCandidate>();
        for (int i = 0; i < 12; i++)
        {
            hardwareCandidates.Add(new HardwareCandidate
            {
                Id = $"hw_{i:D2}",
                Region = new NormalizedRectangle(0.2 + ((i % 4) * 0.2), 0.2 + ((i / 4) * 0.25), 0.05, 0.02),
                Confidence = 0.82
            });
        }

        var cal04StyleContract = new LocalFurnitureContract
        {
            FurnitureBounds = new NormalizedRectangle(0.08, 0.05, 0.84, 0.9),
            StructuralRegions = structuralRegions,
            HardwareCandidates = hardwareCandidates
        };

        var adapted = _adapter.Adapt(cal04StyleContract);

        // Before compaction: prompt with 47 individual component invariants exceeds safety budget!
        var ex = Assert.Throws<InvalidOperationException>(() => PromptCompiler.BuildRestorationPrompt(
            adapted,
            attemptNumber: 1,
            options: new OpenImgOptions { RestorationProfile = "HighQualityConservative", RestorationPromptMaxCharacters = 14000 }));
        Assert.Contains("PromptComplexityExceeded", ex.Message);

        // With compaction: prompt compiles safely within budget
        var report = _compactor.Compact(cal04StyleContract, adapted);
        var compactedPrompt = PromptCompiler.BuildRestorationPrompt(
            adapted,
            attemptNumber: 1,
            options: new OpenImgOptions { RestorationProfile = "HighQualityConservative" },
            assemblies: report.Assemblies);

        Assert.Equal(47, report.RawRegionCount);
        Assert.True(report.CompactedAssemblyCount <= 6, $"Compacted assembly count {report.CompactedAssemblyCount} was expected to be <= 6");
        Assert.True(report.CompactionRatio >= 0.80, $"Compaction ratio {report.CompactionRatio:P1} was expected to be >= 80%");
        Assert.True(compactedPrompt.Length < 14000, $"Compacted prompt ({compactedPrompt.Length} chars) must remain well under 14,000 char budget");
        Assert.True(compactedPrompt.Length <= 11500, $"Compacted prompt ({compactedPrompt.Length} chars) should be safely below 11,500 characters");
    }

    [Fact]
    public void Compaction_PromptCompilationIsDeterministic()
    {
        var contract = new LocalFurnitureContract
        {
            FurnitureBounds = new NormalizedRectangle(0.1, 0.1, 0.8, 0.8),
            StructuralRegions = new List<LocalStructuralRegion>
            {
                new() { Id = "h_01", RegionType = StructuralRegionType.HorizontalDivision, Region = new NormalizedRectangle(0.1, 0.3, 0.8, 0.05) },
                new() { Id = "h_02", RegionType = StructuralRegionType.HorizontalDivision, Region = new NormalizedRectangle(0.1, 0.5, 0.8, 0.05) },
                new() { Id = "v_01", RegionType = StructuralRegionType.VerticalDivision, Region = new NormalizedRectangle(0.3, 0.1, 0.05, 0.8) },
                new() { Id = "v_02", RegionType = StructuralRegionType.VerticalDivision, Region = new NormalizedRectangle(0.6, 0.1, 0.05, 0.8) }
            },
            HardwareCandidates = new List<HardwareCandidate>
            {
                new() { Id = "hw_01", Region = new NormalizedRectangle(0.2, 0.35, 0.04, 0.02) },
                new() { Id = "hw_02", Region = new NormalizedRectangle(0.5, 0.35, 0.04, 0.02) }
            }
        };

        var adapted = _adapter.Adapt(contract);
        var report1 = _compactor.Compact(contract, adapted);
        var prompt1 = PromptCompiler.BuildRestorationPrompt(adapted, attemptNumber: 1, options: new OpenImgOptions { RestorationProfile = "HighQualityConservative" }, assemblies: report1.Assemblies);

        var report2 = _compactor.Compact(contract, adapted);
        var prompt2 = PromptCompiler.BuildRestorationPrompt(adapted, attemptNumber: 1, options: new OpenImgOptions { RestorationProfile = "HighQualityConservative" }, assemblies: report2.Assemblies);

        Assert.Equal(prompt1, prompt2);
        Assert.Equal(report1.CompactedAssemblyCount, report2.CompactedAssemblyCount);
        Assert.Equal(report1.CompactionRatio, report2.CompactionRatio);
    }
}
