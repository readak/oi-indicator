using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TradingPlatform.BusinessLayer;

namespace BinanceOIIndicator;

public sealed class IndicatorBinanceOI : Indicator
{
    private const string BINANCE_FAPI_BASE = "https://fapi.binance.com";

    [InputParameter("Binance Symbol (boş = otomatik)", 0)]
    public string ManualSymbol = "";

    [InputParameter("Güncelleme Aralığı (saniye)", 1, 1, 60, 1, 0)]
    public int UpdateIntervalSeconds = 2;

    [InputParameter("OI Artış Rengi", 3)]
    public Color ColorUp = Color.FromArgb(255, 0, 200, 83);

    [InputParameter("OI Azalış Rengi", 4)]
    public Color ColorDown = Color.FromArgb(255, 234, 57, 67);

    [InputParameter("OI Çizgi Rengi", 5)]
    public Color ColorOILine = Color.FromArgb(255, 0, 150, 255);

    [InputParameter("OI Delta Çizgi Rengi", 6)]
    public Color ColorDeltaLine = Color.FromArgb(255, 255, 165, 0);

    private static readonly HttpClient httpClient = new HttpClient
    {
        Timeout = TimeSpan.FromSeconds(5)
    };

    private Timer pollingTimer;
    private string resolvedSymbol;

    private double oiContracts;
    private double prevOiContracts;
    private double markPrice;
    private double oiUsdt;
    private double prevOiUsdt;
    private double oiDeltaUsdt;
    private double oiDeltaContracts;
    private double fundingRate;
    private long nextFundingTimeMs;
    private DateTime lastUpdateTime;
    private bool isConnected;
    private string statusMessage = "Başlatılıyor...";
    private readonly object lockObj = new object();

    public override string ShortName => $"Binance OI ({resolvedSymbol ?? "?"})";

    public IndicatorBinanceOI() : base()
    {
        Name = "Binance Realtime Open Interest";
        Description = "Binance Futures API üzerinden anlık OI, Funding Rate ve Funding Time";

        AddLineSeries("Open Interest", Color.FromArgb(255, 0, 150, 255), 2, LineStyle.Solid);
        AddLineSeries("OI Delta", Color.Orange, 1, LineStyle.Histogramm);

        SeparateWindow = false;
        OnBackGround = true;
    }

    protected override void OnInit()
    {
        resolvedSymbol = ResolveSymbol();

        LinesSeries[0].Color = ColorOILine;
        LinesSeries[1].Color = ColorDeltaLine;

        if (string.IsNullOrEmpty(resolvedSymbol))
        {
            statusMessage = "Sembol tespit edilemedi!";
            return;
        }

        statusMessage = $"Bağlanıyor: {resolvedSymbol}...";
        StartPolling();
    }

    protected override void OnUpdate(UpdateArgs args)
    {
    }

    public override void OnPaintChart(PaintChartEventArgs args)
    {
        var gr = args.Graphics;
        var rect = args.Rectangle;

        double coins, usdt, prevUsdt, price, deltaUsdt;
        double fRate;
        long fTimeMs;
        bool connected;
        string status;
        DateTime updateTime;

        lock (lockObj)
        {
            coins = oiContracts;
            usdt = oiUsdt;
            prevUsdt = prevOiUsdt;
            price = markPrice;
            deltaUsdt = oiDeltaUsdt;
            fRate = fundingRate;
            fTimeMs = nextFundingTimeMs;
            connected = isConnected;
            status = statusMessage;
            updateTime = lastUpdateTime;
        }

        int panelW = 370;
        int panelH = 175;
        var panelRect = new Rectangle(rect.Right - panelW - 10, rect.Top + 5, panelW, panelH);

        using var bgBrush = new SolidBrush(Color.FromArgb(210, 15, 15, 25));
        gr.FillRectangle(bgBrush, panelRect);
        using var borderPen = new Pen(Color.FromArgb(80, 70, 70, 90));
        gr.DrawRectangle(borderPen, panelRect);

        int x = panelRect.X + 12;
        int y = panelRect.Y + 8;
        int lineHeight = 19;

        using var fontTitle = new Font("Segoe UI", 10, FontStyle.Bold);
        using var fontValue = new Font("Segoe UI", 9, FontStyle.Regular);
        using var fontBig = new Font("Segoe UI", 9, FontStyle.Bold);
        using var fontSmall = new Font("Segoe UI", 7.5f, FontStyle.Regular);

        // --- Title ---
        string statusDot = connected ? "●" : "○";
        var titleColor = connected ? Color.FromArgb(255, 0, 200, 83) : Color.FromArgb(255, 234, 57, 67);
        using var titleBrush = new SolidBrush(titleColor);
        gr.DrawString($"{statusDot} {resolvedSymbol ?? "?"} - Binance OI", fontTitle, titleBrush, x, y);
        y += lineHeight + 3;

        // --- OI USDT (full number) ---
        string oiUsdtStr = usdt > 0
            ? "$" + ((long)Math.Round(usdt)).ToString("N0", CultureInfo.GetCultureInfo("tr-TR"))
            : "---";
        using var labelBrush = new SolidBrush(Color.FromArgb(255, 160, 160, 180));
        using var valueBrush = new SolidBrush(Color.FromArgb(255, 240, 240, 255));
        gr.DrawString("OI (USDT):", fontValue, labelBrush, x, y);
        gr.DrawString(oiUsdtStr, fontBig, valueBrush, x + 100, y);
        y += lineHeight;

        // --- OI Coin + Mark Price ---
        string oiCoinStr = coins > 0
            ? ((long)Math.Round(coins)).ToString("N0", CultureInfo.GetCultureInfo("tr-TR"))
            : "---";
        string priceStr = price > 0 ? $"${price:F4}" : "---";
        using var dimBrush = new SolidBrush(Color.FromArgb(255, 130, 130, 150));
        gr.DrawString($"OI (Coin): {oiCoinStr}", fontSmall, dimBrush, x, y);
        gr.DrawString($"Mark: {priceStr}", fontSmall, dimBrush, x + 200, y);
        y += lineHeight;

        // --- OI Delta ---
        if (usdt > 0 && prevUsdt > 0)
        {
            double deltaPct = (deltaUsdt / prevUsdt) * 100.0;
            string sign = deltaUsdt >= 0 ? "+" : "";
            string deltaFullNum = sign + "$" + ((long)Math.Round(Math.Abs(deltaUsdt))).ToString("N0", CultureInfo.GetCultureInfo("tr-TR"));
            if (deltaUsdt < 0) deltaFullNum = "-$" + ((long)Math.Round(Math.Abs(deltaUsdt))).ToString("N0", CultureInfo.GetCultureInfo("tr-TR"));
            string deltaStr = $"{deltaFullNum} ({sign}{deltaPct:F3}%)";
            var dColor = deltaUsdt >= 0 ? ColorUp : ColorDown;
            using var deltaBrush = new SolidBrush(dColor);
            gr.DrawString("Değişim:", fontValue, labelBrush, x, y);
            gr.DrawString(deltaStr, fontBig, deltaBrush, x + 100, y);
        }
        else
        {
            gr.DrawString("Değişim:", fontValue, labelBrush, x, y);
            using var grayBrush = new SolidBrush(Color.Gray);
            gr.DrawString("---", fontValue, grayBrush, x + 100, y);
        }
        y += lineHeight + 2;

        // --- Funding Rate ---
        string frStr;
        Color frColor;
        if (fRate != 0)
        {
            double frPct = fRate * 100.0;
            frStr = $"{frPct:F4}%";
            frColor = fRate >= 0 ? ColorUp : ColorDown;
        }
        else
        {
            frStr = "---";
            frColor = Color.Gray;
        }
        gr.DrawString("Funding Rate:", fontValue, labelBrush, x, y);
        using var frBrush = new SolidBrush(frColor);
        gr.DrawString(frStr, fontBig, frBrush, x + 120, y);
        y += lineHeight;

        // --- Funding Time Countdown ---
        string ftStr;
        if (fTimeMs > 0)
        {
            var nowUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long remainMs = fTimeMs - nowUtc;
            if (remainMs > 0)
            {
                var remain = TimeSpan.FromMilliseconds(remainMs);
                ftStr = $"{(int)remain.TotalHours:D2}:{remain.Minutes:D2}:{remain.Seconds:D2}";
            }
            else
            {
                ftStr = "Şimdi!";
            }
        }
        else
        {
            ftStr = "---";
        }
        gr.DrawString("Funding Time:", fontValue, labelBrush, x, y);
        using var ftBrush = new SolidBrush(Color.FromArgb(255, 255, 215, 0));
        gr.DrawString(ftStr, fontBig, ftBrush, x + 120, y);
        y += lineHeight;

        // --- Bottom: Update time + Status ---
        string timeStr = updateTime != DateTime.MinValue
            ? updateTime.ToString("HH:mm:ss.ff")
            : "--:--:--.--";
        using var timeBrush = new SolidBrush(Color.FromArgb(255, 100, 100, 120));
        gr.DrawString($"Son: {timeStr}  |  {status}", fontSmall, connected ? titleBrush : timeBrush, x, y);
    }

    protected override void OnClear()
    {
        StopPolling();
    }

    private string ResolveSymbol()
    {
        if (!string.IsNullOrWhiteSpace(ManualSymbol))
            return ManualSymbol.Trim().ToUpperInvariant();

        try
        {
            if (Symbol != null)
            {
                string symName = Symbol.Name ?? "";
                string cleaned = symName
                    .Replace("/", "")
                    .Replace(" vs ", "")
                    .Replace("vs", "")
                    .Replace(" ", "")
                    .Replace("-", "")
                    .ToUpperInvariant()
                    .Trim();

                int perpIdx = cleaned.IndexOf("PERPETUAL", StringComparison.OrdinalIgnoreCase);
                if (perpIdx > 0)
                    cleaned = cleaned.Substring(0, perpIdx);

                if (!string.IsNullOrEmpty(cleaned))
                    return cleaned;
            }
        }
        catch { }

        return null;
    }

    private void StartPolling()
    {
        StopPolling();
        int intervalMs = Math.Max(UpdateIntervalSeconds * 1000, 1000);
        pollingTimer = new Timer(PollOICallback, null, 0, intervalMs);
    }

    private void StopPolling()
    {
        if (pollingTimer != null)
        {
            pollingTimer.Dispose();
            pollingTimer = null;
        }
    }

    private async void PollOICallback(object state)
    {
        if (string.IsNullOrEmpty(resolvedSymbol))
            return;

        try
        {
            string oiUrl = $"{BINANCE_FAPI_BASE}/fapi/v1/openInterest?symbol={resolvedSymbol}";
            string priceUrl = $"{BINANCE_FAPI_BASE}/fapi/v1/premiumIndex?symbol={resolvedSymbol}";

            var oiTask = httpClient.GetStringAsync(oiUrl);
            var priceTask = httpClient.GetStringAsync(priceUrl);

            await Task.WhenAll(oiTask, priceTask);

            string oiResponse = oiTask.Result;
            string priceResponse = priceTask.Result;

            double newOIContracts = 0;
            double newMarkPrice = 0;
            double newFundingRate = 0;
            long newNextFundingTime = 0;

            using (var oiDoc = JsonDocument.Parse(oiResponse))
            {
                if (oiDoc.RootElement.TryGetProperty("openInterest", out var oiProp))
                {
                    string oiStr = oiProp.GetString();
                    double.TryParse(oiStr, NumberStyles.Float, CultureInfo.InvariantCulture, out newOIContracts);
                }
            }

            using (var priceDoc = JsonDocument.Parse(priceResponse))
            {
                var root = priceDoc.RootElement;

                if (root.TryGetProperty("markPrice", out var priceProp))
                {
                    string priceStr = priceProp.GetString();
                    double.TryParse(priceStr, NumberStyles.Float, CultureInfo.InvariantCulture, out newMarkPrice);
                }

                if (root.TryGetProperty("lastFundingRate", out var frProp))
                {
                    string frStr = frProp.GetString();
                    double.TryParse(frStr, NumberStyles.Float, CultureInfo.InvariantCulture, out newFundingRate);
                }

                if (root.TryGetProperty("nextFundingTime", out var ftProp))
                {
                    newNextFundingTime = ftProp.GetInt64();
                }
            }

            if (newOIContracts > 0 && newMarkPrice > 0)
            {
                double newOIUsdt = newOIContracts * newMarkPrice;

                lock (lockObj)
                {
                    if (oiContracts > 0)
                    {
                        prevOiContracts = oiContracts;
                        prevOiUsdt = oiUsdt;
                        oiDeltaContracts = newOIContracts - prevOiContracts;
                        oiDeltaUsdt = newOIUsdt - prevOiUsdt;
                    }
                    else
                    {
                        prevOiContracts = newOIContracts;
                        prevOiUsdt = newOIUsdt;
                        oiDeltaContracts = 0;
                        oiDeltaUsdt = 0;
                    }

                    oiContracts = newOIContracts;
                    markPrice = newMarkPrice;
                    oiUsdt = newOIUsdt;
                    fundingRate = newFundingRate;
                    nextFundingTimeMs = newNextFundingTime;
                    lastUpdateTime = DateTime.Now;
                    isConnected = true;
                    statusMessage = "Bağlı - Canlı Veri";
                }
            }
        }
        catch (HttpRequestException ex)
        {
            lock (lockObj)
            {
                isConnected = false;
                statusMessage = $"Bağlantı hatası: {ex.Message.Substring(0, Math.Min(ex.Message.Length, 40))}";
            }
        }
        catch (TaskCanceledException)
        {
            lock (lockObj)
            {
                isConnected = false;
                statusMessage = "Zaman aşımı";
            }
        }
        catch (JsonException)
        {
            lock (lockObj)
            {
                isConnected = false;
                statusMessage = "JSON parse hatası";
            }
        }
        catch (Exception ex)
        {
            lock (lockObj)
            {
                isConnected = false;
                statusMessage = $"Hata: {ex.Message.Substring(0, Math.Min(ex.Message.Length, 40))}";
            }
        }
    }
}
