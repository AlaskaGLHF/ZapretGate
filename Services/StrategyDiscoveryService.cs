using System.IO;
using ZapretGate.Models;
using ZapretGate.Services.Interfaces;

namespace ZapretGate.Services;

public class StrategyDiscoveryService : IStrategyDiscoveryService
{
    public bool ValidateZapretDirectory(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            return false;
        }

        var binPath = Path.Combine(directoryPath, "bin");
        var winDivertPath = Path.Combine(binPath, "WinDivert.dll");

        if (!File.Exists(winDivertPath))
        {
            return false;
        }
        
        return File.Exists(Path.Combine(binPath, "winws.exe"))
               || File.Exists(Path.Combine(binPath, "winws2.exe"));
    }

    public IReadOnlyList<StrategyModel> DiscoverStrategies(string directoryPath)
    {
        if (!ValidateZapretDirectory(directoryPath))
        {
            
            return Array.Empty<StrategyModel>();
            
        }

        var batFiles = Directory.GetFiles(directoryPath, "general*.bat", SearchOption.TopDirectoryOnly);

        var strategies = batFiles
            .Select(filePath => new StrategyModel
            {
                
                Name = Path.GetFileNameWithoutExtension(filePath),
                FilePath = filePath
                
            })
            
            .OrderBy(s => s.Name)
            .ToList();

        return strategies;
    }
}