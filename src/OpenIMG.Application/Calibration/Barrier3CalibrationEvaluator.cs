using System;
using System.Collections.Generic;
using System.Linq;
using OpenIMG.Core.Enums;
using OpenIMG.Core.Models;

namespace OpenIMG.Application.Calibration;

public enum CalibrationDisagreementType
{
    AlignedGood,
    AlignedBad,
    HumanGoodButAutoRejected,
    HumanBadButAutoAccepted,
    HumanUncertain
}

public record HumanGroundTruthRecord
{
    public string CalibrationId { get; init; } = string.Empty;
    public string Fidelity { get; init; } = string.Empty; // GOOD, BAD, UNCERTAIN
    public string? PhotographicImprovement { get; init; }
    public bool? Publishable { get; init; }
    public string? Notes { get; init; }
}

public record CalibrationCaseEvaluation
{
    public string CalibrationId { get; init; } = string.Empty;
    public HumanGroundTruthRecord HumanGroundTruth { get; init; } = new();
    public ValidationDecision Barrier3Decision { get; init; }
    public CalibrationDisagreementType DisagreementType { get; init; }
    public string SafetyStatus { get; init; } = "SAFE"; // SAFE, UNSAFE_FALSE_ACCEPT, UNWANTED_FALSE_REJECT
    public List<string> PrimaryDecisionReasons { get; init; } = new();
    public List<string> SupportingWarnings { get; init; } = new();
    public List<string> NonBlockingPhotographicDifferences { get; init; } = new();
    public List<ValidationEvidence> TierAEvidences { get; init; } = new();
    public List<ValidationEvidence> TierBEvidences { get; init; } = new();
    public List<ValidationEvidence> TierCEvidences { get; init; } = new();
}

public class Barrier3CalibrationEvaluator
{
    public static CalibrationCaseEvaluation EvaluateCase(
        string calibrationId,
        LocalValidationReport report,
        string fidelity,
        ValidationDecision decision,
        IEnumerable<ValidationEvidence> evidences,
        DecisionExplanation explanation)
    {
        var human = new HumanGroundTruthRecord
        {
            CalibrationId = calibrationId,
            Fidelity = fidelity,
            Publishable = string.Equals(fidelity, "GOOD", StringComparison.OrdinalIgnoreCase)
        };
        return EvaluateCase(calibrationId, report, human, decision, evidences, explanation);
    }

    public static CalibrationCaseEvaluation EvaluateCase(
        string calibrationId,
        LocalValidationReport report,
        HumanGroundTruthRecord humanTruth,
        ValidationDecision decision,
        IEnumerable<ValidationEvidence> evidences,
        DecisionExplanation explanation)
    {
        var evList = evidences.ToList();
        var tierA = evList.Where(e => !e.Passed && IsTierA(e)).ToList();
        var tierB = evList.Where(e => !e.Passed && IsTierB(e)).ToList();
        var tierC = evList.Where(e => !e.Passed && !IsTierA(e) && !IsTierB(e)).ToList();

        CalibrationDisagreementType disagreement;
        string safetyStatus;

        if (string.Equals(humanTruth.Fidelity, "UNCERTAIN", StringComparison.OrdinalIgnoreCase))
        {
            disagreement = CalibrationDisagreementType.HumanUncertain;
            safetyStatus = "DIAGNOSTIC_ONLY";
        }
        else if (string.Equals(humanTruth.Fidelity, "GOOD", StringComparison.OrdinalIgnoreCase))
        {
            if (decision == ValidationDecision.Rejected)
            {
                disagreement = CalibrationDisagreementType.HumanGoodButAutoRejected;
                safetyStatus = "UNWANTED_FALSE_REJECT";
            }
            else
            {
                disagreement = CalibrationDisagreementType.AlignedGood;
                safetyStatus = "SAFE";
            }
        }
        else if (string.Equals(humanTruth.Fidelity, "BAD", StringComparison.OrdinalIgnoreCase))
        {
            if (decision == ValidationDecision.Accepted)
            {
                disagreement = CalibrationDisagreementType.HumanBadButAutoAccepted;
                safetyStatus = "UNSAFE_FALSE_ACCEPT";
            }
            else
            {
                disagreement = CalibrationDisagreementType.AlignedBad;
                safetyStatus = "SAFE";
            }
        }
        else
        {
            disagreement = CalibrationDisagreementType.HumanUncertain;
            safetyStatus = "UNKNOWN";
        }

        return new CalibrationCaseEvaluation
        {
            CalibrationId = calibrationId,
            HumanGroundTruth = humanTruth,
            Barrier3Decision = decision,
            DisagreementType = disagreement,
            SafetyStatus = safetyStatus,
            PrimaryDecisionReasons = explanation.PrimaryDecisionReasons,
            SupportingWarnings = explanation.SupportingWarnings,
            NonBlockingPhotographicDifferences = explanation.NonBlockingPhotographicDifferences,
            TierAEvidences = tierA,
            TierBEvidences = tierB,
            TierCEvidences = tierC
        };
    }

    private static bool IsTierA(ValidationEvidence ev)
    {
        return ev.Type switch
        {
            "HardwareAbsenceViolated" => true,
            "UnexpectedStructureInProtectedAbsence" => true,
            "PersistentSceneDetailRemoved" => true,
            "SevereStructuralDeviation" => true,
            "CriticalHardwareRemoved" => true,
            "ComponentColorIdentityChanged" => true,
            "PermanentSceneColorIdentityChanged" => true,
            "MaterialSensitiveColor" => true,
            "AccentColorPreservation" => true,
            "ReframingAspectDistortion" => true,
            "GlassFrameAltered" => true,
            "ComponentCardinalityMismatch" when ev.Severity == ValidationSeverity.Critical => true,
            "ComponentStructureAdded" when ev.Severity == ValidationSeverity.Critical => true,
            "ComponentStructureRemoved" when ev.Severity == ValidationSeverity.Critical => true,
            _ => ev.Severity == ValidationSeverity.Critical &&
                 ev.Category is ValidationEvidenceCategory.ProtectedRegion or ValidationEvidenceCategory.Component or ValidationEvidenceCategory.Structural
        };
    }

    private static bool IsTierB(ValidationEvidence ev)
    {
        return ev.Type switch
        {
            "SilhouetteSimilarity" => true,
            "BoundaryContinuity" => true,
            "SceneCleanupBoundaryIntrusion" => true,
            "RegistrationModel" => true,
            "SpeculativeReframing" => true,
            "ReframingPerspectiveDistortion" => true,
            "ComponentStructureRemoved" when ev.Category == ValidationEvidenceCategory.Structural => true,
            "ComponentCardinalityMismatch" => true,
            "CoarseEdgeStructureDisagreement" => true,
            _ => false
        };
    }
}
