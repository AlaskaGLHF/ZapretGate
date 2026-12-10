namespace ZapretGate.Models;

// Модель настроек приложения 
public class AppSettings
{
    
    public string ZapretDirectoryPath { get; set; } = string.Empty; // Путь к директории zapret
    public string? SelectedStrategyName { get; set; } // Выбранная стратегия
    public string? RecommendedStrategyName { get; set; } // Рекомендованная стратегия (после тестирования)
    public bool AutoConnectOnStartup { get; set; } = false; // Авто включение выбранной стратегии при запуске
    public string ThemeMode { get; set; } = "Dark"; // Текущая тема приложения
    public bool IsFirstRunCompleted { get; set; } = false; // Флаг первого запуска
}