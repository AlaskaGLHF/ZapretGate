namespace ZapretGate.Models;

// Модель данных стратегии
public class StrategyModel
{
    
    public string Name { get; set; } = string.Empty; // Название стратегии
    public string FilePath { get; set; } = string.Empty; // Путь к стратегии
    public bool IsRecommended { get; set; } // Флаг рекомендованной стратегии

    public string DisplayTitle => IsRecommended ? $" {Name} (Лучшая)" : Name; // Вывод для рекомендованной стратегии
    
}