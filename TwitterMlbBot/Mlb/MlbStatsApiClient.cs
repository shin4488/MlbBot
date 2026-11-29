using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace TwitterMlbBot.Mlb
{
    /// <summary>
    /// MLB公式のStats API（statsapi.mlb.com）からシーズン日程を取得するクライアント。
    /// 認証不要・無料の公開APIのため、キー等の設定は不要
    /// </summary>
    internal class MlbStatsApiClient : ISeasonCalendarProvider
    {
        private readonly HttpClient client;
        // sportId=1 はMLBの指定（Stats APIはマイナーリーグ等も扱うため必須）
        private static readonly string endpointFormat = "https://statsapi.mlb.com/api/v1/seasons/{0}?sportId=1";
        private readonly ILogger<MlbStatsApiClient> logger;

        public MlbStatsApiClient(HttpClient client, ILogger<MlbStatsApiClient> logger)
        {
            this.client = client;
            this.logger = logger;
        }

        public async Task<SeasonCalendar> GetSeasonCalendarAsync(int year)
        {
            string endpoint = string.Format(CultureInfo.InvariantCulture, endpointFormat, year);
            // 通信後のデータ変換とログ出力は、呼び出し元と同じスレッドで行う必要がない。
            // 処理を再開する場所を呼び出し元に合わせるためだけの待ち時間や負担を避ける。
            using HttpResponseMessage response = await client.GetAsync(endpoint).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                // クライアントは取得失敗だけを伝える。投稿続行や通知の判断は実行側の方針に委ねる
                throw new MlbApiException($"{year}年のシーズン日程", response.StatusCode);
            }

            string responseBody = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            SeasonCalendar calendar = ParseSeasonCalendar(responseBody, year);
            logger.LogInformation(
                "Season calendar fetched: {Year} regular season runs {StartDate} to {EndDate}",
                year, calendar.RegularSeasonStartDate, calendar.RegularSeasonEndDate);
            return calendar;
        }

        /// <summary>
        /// Stats APIのレスポンスからシーズン日程を取り出す
        /// </summary>
        private static SeasonCalendar ParseSeasonCalendar(string responseBody, int year)
        {
            SeasonsResponse parsed;
            try
            {
                parsed = JsonSerializer.Deserialize<SeasonsResponse>(responseBody)
                    ?? throw new MlbApiException($"MLB公式の日程情報から{year}年のシーズンを特定できないため、シーズン中かを判断できません。");
            }
            catch (JsonException exception)
            {
                // Message・Path・内部例外には応答の断片が入りうるため、数値の解析位置だけを残す。
                throw new MlbApiException(
                    $"MLB公式の{year}年の日程情報の解析に失敗したため、シーズン中かを判断できません。（0始まりの行番号: {exception.LineNumber?.ToString() ?? "不明"}、行内バイト位置: {exception.BytePositionInLine?.ToString() ?? "不明"}）");
            }

            SeasonResponse season = parsed.GetSeason(year);
            return season.ToSeasonCalendar(year);
        }

        // Stats APIレスポンスの形（このクライアント内だけの転送用の型。ドメインにはSeasonCalendarへ変換して渡す）
        private sealed record SeasonsResponse(
            [property: JsonPropertyName("seasons")] List<SeasonResponse?>? Seasons)
        {
            public SeasonResponse GetSeason(int year)
            {
                // 開幕日・終了日の年だけでは、どのシーズンの日程かは確認できない。
                // 応答順に依存せずシーズンIDで選び、複数候補があれば推測せず取得失敗にする。
                string seasonId = year.ToString(CultureInfo.InvariantCulture);
                SeasonResponse[] matchingSeasons = Seasons?.OfType<SeasonResponse>()
                    .Where(season => season.SeasonId == seasonId).ToArray() ?? [];
                bool canIdentifySeason = matchingSeasons.Length == 1;
                if (!canIdentifySeason)
                {
                    throw new MlbApiException($"MLB公式の日程情報から{year}年のシーズンを特定できないため、シーズン中かを判断できません。");
                }

                return matchingSeasons[0];
            }
        }

        private sealed record SeasonResponse(
            [property: JsonPropertyName("seasonId")] string? SeasonId,
            [property: JsonPropertyName("regularSeasonStartDate")] DateOnly? RegularSeasonStartDate,
            [property: JsonPropertyName("regularSeasonEndDate")] DateOnly? RegularSeasonEndDate)
        {
            public SeasonCalendar ToSeasonCalendar(int year)
            {
                DateOnly startDate = RegularSeasonStartDate
                    ?? throw new MlbApiException($"MLB公式の日程情報に{year}年のレギュラーシーズン開幕日が記載されていません。");
                DateOnly endDate = RegularSeasonEndDate
                    ?? throw new MlbApiException($"MLB公式の日程情報に{year}年のレギュラーシーズン終了日が記載されていません。");
                bool isRequestedSeason = startDate.Year == year && endDate.Year == year && startDate <= endDate;
                // 別の年の日程や、開幕日が終了日より後の日程を使うと、シーズン中の日も開幕前・終了後と判定する。
                // 誤った投稿停止を防ぐため、この応答は取得失敗として扱う。
                // BotRunnerの日程取得失敗時の方針に従い、シーズン中でありうる時期は投稿を続ける。
                if (!isRequestedSeason)
                {
                    throw new MlbApiException(
                        $"取得した日程（開幕日 {startDate:yyyy-MM-dd}、終了日 {endDate:yyyy-MM-dd}）を{year}年のレギュラーシーズンの期間として扱えないため、シーズン中かを判断できません。");
                }

                return new SeasonCalendar(startDate, endDate);
            }
        }
    }
}
