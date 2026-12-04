using System.IO;
using System.Text.Json;

namespace SeewoInkBoard.Services;

public sealed class FlashcardItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Front { get; set; } = string.Empty;
    public string Back { get; set; } = string.Empty;
    /// <summary>0 = 未复习, 1 = 难, 2 = 一般, 3 = 简单（已掌握）</summary>
    public int MasteryLevel { get; set; }
    public int ReviewCount { get; set; }
}

public sealed class FlashcardDeck
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "默认卡组";
    public List<FlashcardItem> Cards { get; set; } = new();
}

/// <summary>
/// 类似 GoodNotes 闪卡服务：卡组管理、正反面记忆卡片、间隔复习掌握度持久化。
/// </summary>
public static class FlashcardService
{
    private static readonly string StorePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SeewoInkBoard",
        "flashcards.json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true
    };

    public static List<FlashcardDeck> LoadDecks()
    {
        try
        {
            if (File.Exists(StorePath))
            {
                string json = File.ReadAllText(StorePath);
                var decks = JsonSerializer.Deserialize<List<FlashcardDeck>>(json, JsonOpts);
                if (decks is { Count: > 0 })
                    return decks;
            }
        }
        catch { }

        var defaults = CreateDefaultDecks();
        SaveDecks(defaults);
        return defaults;
    }

    public static void SaveDecks(List<FlashcardDeck> decks)
    {
        try
        {
            string? dir = Path.GetDirectoryName(StorePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(StorePath, JsonSerializer.Serialize(decks, JsonOpts));
        }
        catch { }
    }

    private static List<FlashcardDeck> CreateDefaultDecks()
    {
        return
        [
            new FlashcardDeck
            {
                Name = "数学公式",
                Cards =
                [
                    new FlashcardItem
                    {
                        Front = "一元二次方程求根公式",
                        Back = "ax² + bx + c = 0 (a ≠ 0)\n\nx = (-b ± √(b² - 4ac)) / 2a"
                    },
                    new FlashcardItem
                    {
                        Front = "三角函数二倍角公式 (sin 2α, cos 2α)",
                        Back = "sin 2α = 2 sin α cos α\ncos 2α = cos²α - sin²α = 2cos²α - 1 = 1 - 2sin²α"
                    },
                    new FlashcardItem
                    {
                        Front = "均值不等式（基本不等式）",
                        Back = "对于正实数 a, b：\n(a + b) / 2 ≥ √(ab)\n当且仅当 a = b 时取等号"
                    }
                ]
            },
            new FlashcardDeck
            {
                Name = "课堂速记",
                Cards =
                [
                    new FlashcardItem
                    {
                        Front = "如何使用闪卡复习？",
                        Back = "点击卡片或按空格键翻转查看答案。\n底部点击「难 / 一般 / 简单」标记掌握程度。"
                    }
                ]
            }
        ];
    }
}
