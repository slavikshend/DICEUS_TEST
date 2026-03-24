using Microsoft.Extensions.Caching.Memory;
using Mindee;
using Mindee.Input;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using Telegram.Bot;
using Telegram.Bot.Polling;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;
using QuestDocument = QuestPDF.Fluent.Document;

internal class Program
{
    private static readonly string token = Environment.GetEnvironmentVariable("TELEGRAM_BOT_TOKEN")
        ?? throw new Exception("Environment variable 'TELEGRAM_BOT_TOKEN' is not set.");

    private static readonly string mindeeKey = Environment.GetEnvironmentVariable("MINDEE_API_KEY")
        ?? throw new Exception("Environment variable 'MINDEE_API_KEY' is not set.");

    private static readonly string PassportModelId = Environment.GetEnvironmentVariable("PASSPORT_MODEL_ID")
        ?? "184d0987-bd29-436d-906e-878f6e259f04";

    private static readonly string VidModelId = Environment.GetEnvironmentVariable("VID_MODEL_ID")
        ?? "132646c0-5145-4684-8421-e28e7105e343";

    private static readonly Dictionary<string, string> FieldNamesMap = new()
    {
        { "given_names", "Given Names" },
        { "surnames", "Surnames" },
        { "date_of_birth", "Date of Birth" },
        { "place_of_birth", "Place of Birth" },
        { "passport_number", "Passport Number" },
        { "issuing_country", "Issuing Country" },
        { "nationality", "Nationality" },
        { "date_of_issue", "Date of Issue" },
        { "date_of_expiry", "Date of Expiry" },
        { "sex", "Sex" },
        { "mrz_line_1", "MRZ Line 1" },
        { "mrz_line_2", "MRZ Line 2" },
        { "document_number", "Document Number" },
        { "vin", "Vehicle Identification Number (VIN)" },
        { "make", "Make" },
        { "model", "Model" },
        { "year", "Year" },
        { "license_plate_number", "License Plate Number" },
        { "owner_name", "Owner Name" },
        { "owner_address", "Owner Address" },
        { "issue_date", "Issue Date" },
        { "expiration_date", "Expiration Date" }
    };

    public enum UserState { WaitingForDocuments, ConfirmingData, ConfirmingPrice }

    public class UserSession
    {
        public UserState CurrentState { get; set; }
        public string? PassportFileId { get; set; }
        public string? VidFileId { get; set; }
        public Dictionary<string, string> ExtractedData { get; set; } = new();
        public bool PriceRejectedOnce { get; set; }
    }

    private static readonly IMemoryCache Cache = new MemoryCache(new MemoryCacheOptions());
    private static ITelegramBotClient? _botClient;

    private static readonly MemoryCacheEntryOptions CacheOptions = new MemoryCacheEntryOptions()
        .SetSlidingExpiration(TimeSpan.FromMinutes(30))
        .RegisterPostEvictionCallback(OnSessionExpired);

    private async static Task Main(string[] args)
    {
        QuestPDF.Settings.License = LicenseType.Community;
        _botClient = new TelegramBotClient(token);

        using CancellationTokenSource cts = new();
        _botClient.StartReceiving(
            updateHandler: UpdateHandler,
            errorHandler: ErrorHandler,
            receiverOptions: new ReceiverOptions
            {
                AllowedUpdates = Array.Empty<UpdateType>()
            },
            cancellationToken: cts.Token
        );

        Console.WriteLine("Bot is listening...");

        var builder = WebApplication.CreateBuilder(args);
        var port = Environment.GetEnvironmentVariable("PORT") ?? "8080";
        builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
        var app = builder.Build();
        app.MapGet("/", () => "Car Insurance Bot is running!");
        app.MapGet("/health", () => Results.Ok());
        Console.WriteLine($"Web server started on port {port}. Press Ctrl+C to stop.");
        await app.RunAsync(cts.Token);
    }

    private static string SessionKey(long chatId) => $"session:{chatId}";
    private static UserSession? GetSession(long chatId) => Cache.TryGetValue(SessionKey(chatId), out UserSession? s) ? s : null;
    private static void SaveSession(long chatId, UserSession session) => Cache.Set(SessionKey(chatId), session, CacheOptions);
    private static void RemoveSession(long chatId) => Cache.Remove(SessionKey(chatId));

    private static async Task UpdateHandler(ITelegramBotClient client, Update update, CancellationToken ct)
    {
        if (update.Message is not { } message) return;
        var chatId = message.From!.Id;

        if (message.Text == "/cancel" || message.Text == "/reset")
        {
            RemoveSession(chatId);
            await client.SendMessage(chatId, "❌ Session cancelled. Send /start to begin again.", replyMarkup: new ReplyKeyboardRemove(), cancellationToken: ct);
            return;
        }

        if (message.Text == "/start")
        {
            string firstName = message.From?.FirstName ?? "there";
            await client.SendMessage(chatId,
                $"Hello, {firstName}! 👋\n\n" +
                "I am your <b>Car Insurance Assistant</b>\n\n" +
                "Please upload <b>documents one by one</b>:\n" +
                "📄 <b>Passport</b>\n" +
                "🚗 <b>Vehicle identification document</b> (VIN/Registration)\n\n",
                parseMode: ParseMode.Html, cancellationToken: ct);

            SaveSession(chatId, new UserSession { CurrentState = UserState.WaitingForDocuments });
            return;
        }

        var session = GetSession(chatId);
        if (session is null)
        {
            await client.SendMessage(chatId, "Please send /start to begin.", cancellationToken: ct);
            return;
        }

        switch (session.CurrentState)
        {
            case UserState.WaitingForDocuments:
                await HandleWaitingForDocuments(client, message, chatId, session, ct);
                break;
            case UserState.ConfirmingData:
                await HandleConfirmingData(client, message, chatId, session, ct);
                break;
            case UserState.ConfirmingPrice:
                await HandleConfirmingPrice(client, message, chatId, session, ct);
                break;
        }
    }

    private static async Task HandleWaitingForDocuments(ITelegramBotClient client, Message message, long chatId, UserSession session, CancellationToken ct)
    {
        var fileId = ExtractFileId(message);
        if (fileId is null) return;

        bool isPassport = session.PassportFileId == null;
        string modelId = isPassport ? PassportModelId : VidModelId;

        await client.SendMessage(chatId, $"⏳ <b>AI is analyzing your {(isPassport ? "Passport" : "VID")}...</b>", parseMode: ParseMode.Html, cancellationToken: ct);

        var data = await GetMindeeDataSdk(fileId, modelId);

        if (data.Count > 0)
        {
            foreach (var item in data) session.ExtractedData[item.Key] = item.Value;

            var listItems = data.Select(x =>
            {
                string friendlyName = FieldNamesMap.ContainsKey(x.Key) ? FieldNamesMap[x.Key] : x.Key.Replace("_", " ");
                return $"🔹 <b>{friendlyName}:</b> {x.Value}";
            });

            string summary = string.Join("\n", listItems);

            if (isPassport)
            {
                session.PassportFileId = fileId;
                await client.SendMessage(chatId, $"✅ <b>Passport Processed!</b>\n\n{summary}\n\nNow, please send your <b>Vehicle Identification Document (VID)</b>.", parseMode: ParseMode.Html, cancellationToken: ct);
            }
            else
            {
                session.VidFileId = fileId;
                await client.SendMessage(chatId, $"✅ <b>VID Processed!</b>\n\n{summary}", parseMode: ParseMode.Html, cancellationToken: ct);
                await ShowSummaryAndConfirm(client, chatId, session, ct);
            }
            SaveSession(chatId, session);
        }
        else
        {
            await client.SendMessage(chatId, "❌ AI could not read the data. Please ensure the document is clearly visible.", cancellationToken: ct);
        }
    }

    private static async Task<Dictionary<string, string>> GetMindeeDataSdk(string fileId, string modelId)
    {
        var extractedData = new Dictionary<string, string>();
        try
        {
            var tgFile = await _botClient!.GetFile(fileId);
            using var ms = new MemoryStream();
            await _botClient.DownloadFile(tgFile.FilePath!, ms);

            var mindeeClient = new MindeeClientV2(mindeeKey);
            var inputSource = new LocalInputSource(ms.ToArray(), "doc.jpg");

            var response = await mindeeClient.EnqueueAndGetInferenceAsync(inputSource, new InferenceParameters(modelId));
            var fields = response.Inference.Result.Fields;

            if (fields is IEnumerable<KeyValuePair<string, Mindee.Parsing.V2.Field.DynamicField>> dictionary)
            {
                foreach (var field in dictionary)
                {
                    var val = field.Value?.ToString();
                    if (!string.IsNullOrEmpty(val)) extractedData[field.Key] = val;
                }
            }
        }
        catch (Exception ex) { Console.WriteLine($"Mindee Error: {ex.Message}"); }
        return extractedData;
    }

    private static async Task ShowSummaryAndConfirm(ITelegramBotClient client, long chatId, UserSession session, CancellationToken ct)
    {
        session.CurrentState = UserState.ConfirmingData;
        SaveSession(chatId, session);
        await SendConfirmKeyboard(client, chatId, "✅ <b>All documents analyzed!</b>\n\nPlease review the data above. Is everything correct?", ct);
    }

    private static async Task HandleConfirmingData(ITelegramBotClient client, Message message, long chatId, UserSession session, CancellationToken ct)
    {
        if (message.Text == "✅ Yes")
        {
            session.CurrentState = UserState.ConfirmingPrice;
            SaveSession(chatId, session);
            await client.SendMessage(chatId, "💰 The insurance price for your vehicle is <b>$100/year</b>.\n\nDo you agree to purchase?", parseMode: ParseMode.Html, replyMarkup: new ReplyKeyboardMarkup(new[] { new KeyboardButton[] { "✅ Purchase", "❌ No, I don't agree" } }) { ResizeKeyboard = true }, cancellationToken: ct);
        }
        else if (message.Text == "❌ No")
        {
            RemoveSession(chatId);
            await client.SendMessage(chatId, "🔄 I'm sorry the data was incorrect. Let's try again.\n\nPlease upload your <b>Passport</b> first.", parseMode: ParseMode.Html, replyMarkup: new ReplyKeyboardRemove(), cancellationToken: ct);
            SaveSession(chatId, new UserSession { CurrentState = UserState.WaitingForDocuments });
        }
    }

    private static async Task HandleConfirmingPrice(ITelegramBotClient client, Message message, long chatId, UserSession session, CancellationToken ct)
    {
        if (message.Text == "✅ Purchase")
        {
            await client.SendMessage(chatId, "📄 Generating your official insurance receipt...", cancellationToken: ct);
            var pdfBytes = GenerateReceipt(session);
            using var pdfStream = new MemoryStream(pdfBytes);
            await client.SendDocument(chatId, InputFile.FromStream(pdfStream, "Insurance_Receipt.pdf"), caption: "🎉 Congratulations! Your car insurance is now active.", cancellationToken: ct);
            RemoveSession(chatId);
        }
        else if (message.Text == "❌ No, I don't agree")
        {
            if (!session.PriceRejectedOnce)
            {
                session.PriceRejectedOnce = true;
                SaveSession(chatId, session);
                await client.SendMessage(chatId, "⚠️ I apologize, but $100/year is our <b>only available fixed price</b> at the moment.\n\nWould you like to proceed with the purchase anyway?",
                    parseMode: ParseMode.Html,
                    replyMarkup: new ReplyKeyboardMarkup(new[] { new KeyboardButton[] { "✅ Purchase", "❌ Cancel Forever" } }) { ResizeKeyboard = true },
                    cancellationToken: ct);
            }
            else
            {
                RemoveSession(chatId);
                await client.SendMessage(chatId, "❌ Purchase cancelled. We hope to see you again!", replyMarkup: new ReplyKeyboardRemove(), cancellationToken: ct);
            }
        }
        else if (message.Text == "❌ Cancel Forever")
        {
            RemoveSession(chatId);
            await client.SendMessage(chatId, "❌ Purchase cancelled. Feel free to return anytime!", replyMarkup: new ReplyKeyboardRemove(), cancellationToken: ct);
        }
    }

    private static byte[] GenerateReceipt(UserSession session)
    {
        return QuestDocument.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(PageSizes.A4);
                page.Margin(2, Unit.Centimetre);
                page.Header().Text("OFFICIAL INSURANCE RECEIPT").FontSize(24).SemiBold().FontColor(Colors.Blue.Darken2);
                page.Content().PaddingVertical(10).Column(c =>
                {
                    c.Spacing(8);
                    c.Item().LineHorizontal(1);
                    foreach (var item in session.ExtractedData)
                    {
                        string friendlyName = FieldNamesMap.ContainsKey(item.Key) ? FieldNamesMap[item.Key] : item.Key;
                        c.Item().Row(row =>
                        {
                            row.RelativeItem().Text(friendlyName).SemiBold();
                            row.RelativeItem().AlignRight().Text(item.Value);
                        });
                    }
                    c.Item().PaddingTop(20).LineHorizontal(2);
                    c.Item().Row(row =>
                    {
                        row.RelativeItem().Text("TOTAL PREMIUM PAID:").FontSize(16).Bold();
                        row.RelativeItem().AlignRight().Text("$100.00").FontSize(16).Bold();
                    });
                });
                page.Footer().AlignCenter().Text(x => x.Span($"Issued via AI Assistant on: {DateTime.Now:f}"));
            });
        }).GeneratePdf();
    }

    private static async Task SendConfirmKeyboard(ITelegramBotClient client, long chatId, string text, CancellationToken ct)
    {
        await client.SendMessage(chatId, text, parseMode: ParseMode.Html, replyMarkup: new ReplyKeyboardMarkup(new[] { new KeyboardButton[] { "✅ Yes", "❌ No" } }) { ResizeKeyboard = true }, cancellationToken: ct);
    }

    private static string? ExtractFileId(Message message)
    {
        if (message.Photo is { } photos) return photos.Last().FileId;
        if (message.Document is { } doc && (doc.MimeType!.StartsWith("image/") || doc.MimeType == "application/pdf")) return doc.FileId;
        return null;
    }

    private static async void OnSessionExpired(object key, object? value, EvictionReason reason, object? state)
    {
        if (reason == EvictionReason.Expired && _botClient != null)
        {
            long.TryParse(key.ToString()!.Replace("session:", ""), out var chatId);
            try { await _botClient.SendMessage(chatId, "⏰ Your session has expired due to inactivity. Please /start again."); } catch { }
        }
    }

    private static Task ErrorHandler(ITelegramBotClient client, Exception ex, CancellationToken ct) { Console.WriteLine($"API Error: {ex.Message}"); return Task.CompletedTask; }
}