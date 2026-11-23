using System.Security.Cryptography;
using System.Text.Json;
using OpenIMG.Application.Abstractions.Analysis;
using OpenIMG.Application.Abstractions.Validation;
using OpenIMG.Application.Analysis;
using OpenIMG.Application.Validation;
using OpenIMG.Core.Models;
namespace OpenIMG.Application.Calibration;
public sealed class Phase4C2HistoricalRevalidationService
{
 readonly ILocalAnalysisEngine _local; readonly ILocalToFurnitureAnalysisAdapter _adapter; readonly ILocalImageValidator _validator; readonly ValidationDecisionEngine _decision;
 public Phase4C2HistoricalRevalidationService(ILocalAnalysisEngine l,ILocalToFurnitureAnalysisAdapter a,ILocalImageValidator v,ValidationDecisionEngine d){_local=l;_adapter=a;_validator=v;_decision=d;}
 public async Task RunAsync(string root,CancellationToken ct=default){var original=@"E:\IMAGENES TEST\20170521_151003.jpg";if(!File.Exists(original))throw new FileNotFoundException("CAL01 original",original);var contract=await _local.AnalyzeAsync(original,ct);var analysis=_adapter.Adapt(contract);var dir=Path.Combine(root,"calibration","phase4c2");Directory.CreateDirectory(dir);foreach(var id in new[]{"A","B"}){var p=Path.Combine(root,"calibration","phase4c-live","CAL01",id=="A"?"candidate_A_local.png":"candidate_B_gemini.png");if(!File.Exists(p))throw new FileNotFoundException("CAL01 candidate",p);var report=await _validator.ValidateAsync(original,p,analysis,Path.Combine(dir,"diagnostics_"+id),"CAL01_historical_"+id,ct);var decision=_decision.EvaluateLocalReport(report,out var evidence);var payload=new{CandidatePath=p,CandidateSha256=await Hash(p,ct),PreviousAutomatedDecision=id=="A"?"REJECTED":"ACCEPTED",NewAutomatedDecision=decision.ToString(),HumanGroundTruth="BAD",LocalValidationReport=report,AllCriticalOrWarningEvidence=evidence.Where(x=>!x.Passed).ToList()};await File.WriteAllTextAsync(Path.Combine(dir,"historical_revalidation_"+id+".json"),JsonSerializer.Serialize(payload,new JsonSerializerOptions{WriteIndented=true}),ct);}}
 static async Task<string> Hash(string p,CancellationToken ct){await using var s=File.OpenRead(p);return Convert.ToHexString(await SHA256.HashDataAsync(s,ct));}
}
