using System.ClientModel;
using System.ComponentModel;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenAI;
using Spectre.Console;

namespace LLM;

internal class Program
{
    private static async Task Main(string[] args)
    {
        var notesPath = Path.Combine(AppContext.BaseDirectory, "notes.txt");
        if (!File.Exists(notesPath))
        {
            await File.WriteAllTextAsync(notesPath, """
                Projekt: System rezerwacji sal
                Status: Wersja testowa v0.4
                Uwaga: Termin oddania dokumentacji to 20 grudnia.
                Budzet pozostaly: 4200 PLN
                """);
        }

        var builder = Host.CreateApplicationBuilder(args);
        builder.Configuration.AddUserSecrets<Program>();
        builder.Services.AddSingleton(new NotesStorage(notesPath));

        builder.Services.AddChatClient(sp =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            var apiKey = config["OpenRouter:ApiKey"]
                ?? throw new InvalidOperationException("Missing API key. Ustaw OpenRouter:ApiKey w dotnet user-secrets.");

            var openAiClient = new OpenAIClient(
                new ApiKeyCredential(apiKey),
                new OpenAIClientOptions
                {
                    Endpoint = new Uri("https://openrouter.ai/api/v1")
                });

            return openAiClient
                .GetChatClient("openrouter/free")
                .AsIChatClient()
                .AsBuilder()
                .UseLogging()
                .UseFunctionInvocation()
                .Build(sp);
        });

        using var host = builder.Build();
        var chatClient = host.Services.GetRequiredService<IChatClient>();

        AnsiConsole.Clear();
        AnsiConsole.Write(new FigletText("LLM CLI").Color(Color.Cyan1));
        AnsiConsole.Write(new Panel(
            "[bold]Projekt:[/] LLM\n" +
            "[bold]Dostawca:[/] OpenRouter ([green]openrouter/free[/])\n" +
            "[bold]Funkcje:[/] Suma kontrolna Luhna, Notatki z pliku, Kodowanie Morse'a\n" +
            "[grey]Komendy: [white]/exit[/] (wyjście), [white]/clear[/] (czyszczenie historii)[/]")
            .BorderColor(Color.Blue));

        List<ChatMessage> history =
        [
            new(ChatRole.System,
                "Jesteś asystentem w konsoli. Korzystaj z dostępnych narzędzi przy pytaniach o algorytm Luhna " +
                "(cyfra kontrolna / walidacja), notatki projektowe z pliku oraz kodowanie na alfabet Morse'a. Odpowiadaj po polsku.")
        ];

        var chatOptions = new ChatOptions
        {
            Tools =
            [
                AIFunctionFactory.Create(
                    ([Description("Ciąg cyfr (bez lub ze spacjami/myślnikami), dla którego należy wyliczyć cyfrę kontrolną Luhna")] string digits) =>
                        AiFunctions.GenerateLuhnCheckDigit(digits),
                    name: "GenerateLuhnCheckDigit",
                    description: "Wylicza cyfrę kontrolną algorytmu Luhna dla podanego ciągu cyfr i zwraca pełny numer."),

                AIFunctionFactory.Create(
                    () => AiFunctions.GetLocalProjectNotes(),
                    name: "GetLocalProjectNotes",
                    description: "Odczytuje notatki projektowe ze stałego pliku notes.txt w katalogu aplikacji. Nie przyjmuje żadnych parametrów.")
                ,
                AIFunctionFactory.Create(
                    ([Description("Tekst do zakodowania na alfabet Morse'a")] string text) =>
                        AiFunctions.ConvertTextToMorse(text),
                    name: "ConvertTextToMorse",
                    description: "Konwertuje podany tekst na kod Morse'a (litery A-Z, cyfry 0-9, spacje).")
            ]
        };

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        while (!cts.IsCancellationRequested)
        {
            var userInput = AnsiConsole.Prompt(
                new TextPrompt<string>("[bold green]Ty>[/]")
                    .AllowEmpty());

            if (string.IsNullOrWhiteSpace(userInput))
                continue;

            if (userInput.Equals("/exit", StringComparison.OrdinalIgnoreCase))
                break;

        if (userInput.Equals("/clear", StringComparison.OrdinalIgnoreCase))
        {
            history.RemoveRange(1, history.Count - 1);
            AnsiConsole.Clear();
            AnsiConsole.Write(new FigletText("LLM CLI").Color(Color.Cyan1));
            AnsiConsole.Write(new Panel(
                "[bold]Projekt:[/] LLM\n" +
                "[bold]Dostawca:[/] OpenRouter ([green]openrouter/free[/])\n" +
                "[bold]Funkcje:[/] Suma kontrolna Luhna, Notatki z pliku, Kodowanie Morse'a\n" +
                "[grey]Komendy: [white]/exit[/] (wyjście), [white]/clear[/] (czyszczenie historii)[/]")
                .BorderColor(Color.Blue));
            AnsiConsole.MarkupLine("[yellow]Historia rozmowy i ekran zostały wyczyszczone.[/]");
            continue;
        }

            history.Add(new ChatMessage(ChatRole.User, userInput));
            var responseBuilder = new StringBuilder();

            try
            {
                AnsiConsole.Markup("[bold cyan]Asystent>[/] ");

                await foreach (var update in chatClient.GetStreamingResponseAsync(history, chatOptions, cts.Token))
                {
                    if (!string.IsNullOrEmpty(update.Text))
                    {
                        Console.Write(update.Text);
                        responseBuilder.Append(update.Text);
                    }
                }

                Console.WriteLine();
                history.Add(new ChatMessage(ChatRole.Assistant, responseBuilder.ToString()));
            }
            catch (OperationCanceledException)
            {
                AnsiConsole.MarkupLine("\n[yellow]Przerwano działanie.[/]");
                break;
            }
            catch (Exception ex)
            {
                AnsiConsole.WriteException(ex, ExceptionFormats.ShortenEverything);
            }
        }
    }
}

internal sealed record NotesStorage(string FilePath);

internal static class AiFunctions
{
    private static readonly Dictionary<char, string> MorseMap = new()
    {
        ['A'] = ".-",   ['B'] = "-...", ['C'] = "-.-.", ['D'] = "-..",  ['E'] = ".",
        ['F'] = "..-.", ['G'] = "--.",  ['H'] = "....", ['I'] = "..",   ['J'] = ".---",
        ['K'] = "-.-",  ['L'] = ".-..", ['M'] = "--",   ['N'] = "-.",   ['O'] = "---",
        ['P'] = ".--.", ['Q'] = "--.-", ['R'] = ".-.",  ['S'] = "...",  ['T'] = "-",
        ['U'] = "..-",  ['V'] = "...-", ['W'] = ".--",  ['X'] = "-..-", ['Y'] = "-.--",
        ['Z'] = "--..", ['0'] = "-----",['1'] = ".----",['2'] = "..---",['3'] = "...--",
        ['4'] = "....-",['5'] = ".....",['6'] = "-....",['7'] = "--...",['8'] = "---..",
        ['9'] = "----."
    };

    public static string GenerateLuhnCheckDigit(string digits)
    {
        if (string.IsNullOrWhiteSpace(digits))
            return "Błąd: podano pusty ciąg znaków.";

        var cleaned = new string(digits.Where(char.IsDigit).ToArray());
        if (cleaned.Length == 0)
            return "Błąd: brak cyfr w podanym ciągu.";

        int sum = 0;
        bool doubleNext = true;

        for (int i = cleaned.Length - 1; i >= 0; i--)
        {
            int d = cleaned[i] - '0';
            if (doubleNext)
            {
                d *= 2;
                if (d > 9)
                    d -= 9;
            }
            sum += d;
            doubleNext = !doubleNext;
        }

        int checkDigit = (10 - (sum % 10)) % 10;
        return $"Cyfra kontrolna: {checkDigit} | Pełny numer: {cleaned}{checkDigit}";
    }

    public static string GetLocalProjectNotes()
    {
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "notes.txt"),
            Path.Combine(Directory.GetCurrentDirectory(), "notes.txt")
        ];

        var existingPath = candidates.FirstOrDefault(File.Exists);
        if (existingPath is null)
            return "Nie znaleziono pliku notes.txt w katalogu aplikacji ani w katalogu roboczym.";

        return File.ReadAllText(existingPath);
    }

    public static string ConvertTextToMorse(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "Podano pusty tekst.";

        var parts = new List<string>();
        var unsupported = new List<char>();

        foreach (var ch in text.ToUpperInvariant())
        {
            if (ch == ' ')
            {
                parts.Add("/");
            }
            else if (MorseMap.TryGetValue(ch, out var code))
            {
                parts.Add(code);
            }
            else
            {
                unsupported.Add(ch);
            }
        }

        var result = string.Join(" ", parts);
        return unsupported.Count == 0
            ? result
            : $"{result} (pominięto nieobsługiwane znaki: {string.Join(", ", unsupported.Distinct())})";
    }
}