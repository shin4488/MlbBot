# 投稿仕様と開発ガイド

MLBボットの投稿スケジュール、順位表の作り方、失敗したときの動作、各クラスの役割をまとめます。

## 処理フロー

```mermaid
flowchart LR
    S["実行グループ・対象日（現地前日）の決定"] --> A["シーズン日程の確認・判定"] --> B["順位データ取得・整合性検証"]
    B --> C["文面生成・文字数判定"] --> D["X（旧Twitter）へ投稿"]
```

ボットは年間を通して定期実行されますが、シーズン期間やデータの状態に応じて投稿要否を判定します。起動スケジュールは [インフラ設定](../infra/environments/prod/main.tf)、投稿種別や文面生成ルールは [TweetComposer](../TwitterMlbBot/Composing/TweetComposer.cs) で定義されています。

## 投稿対象と対象日の算出

### グループ別の投稿スケジュール

| グループ | 代表タイムゾーン | 起動時刻（現地時間） | 投稿対象 |
| --- | --- | --- | --- |
| East | America/New_York | 07:00 | AL East・NL East |
| Central | America/Chicago | 07:00 | AL Central・NL Central |
| West | America/Los_Angeles | 07:00 | AL West・NL West（表示日が8月以降はAL/NLワイルドカードも追加） |

### 算出ルールとデータ取得仕様

| 項目 | 仕様 | 詳細・具体例 |
| --- | --- | --- |
| 起動時刻 | 各代表タイムゾーンの現地時間 07:00 | 夏時間の切り替えは、EventBridge Scheduler のタイムゾーン指定と、アプリでのタイムゾーン変換で反映 |
| 表示日（対象日） | 各代表タイムゾーンの前日日付 | ・順位取得年も前日の年を使用（起動引数で年を指定した場合はその年）<br>・レギュラーシーズン開幕日の翌朝の実行（開幕日分）から、最終日の翌朝の実行（最終日分）まで順位を投稿<br>・ワイルドカードの例: Westグループの8月1日朝の実行（7月31日分）は投稿せず、8月2日朝の実行（8月1日分）から投稿 |
| 取得するデータ | 起動時点でAPIから取得した最新順位 | ・前日の全試合終了や反映完了の待機・照合・再確認は行わない<br>・試合がない日や全試合延期の日でも、正常な順位データが取得できれば投稿 |

## 投稿・スキップの判定条件

| 日程・順位の状態 | 動作 | ログ記録・通知 |
| --- | --- | --- |
| レギュラーシーズン開幕日の前日まで | 順位取得・投稿をスキップ | 正常終了（ログ記録のみ） |
| 開幕日から最終日まで | 順位を取得し、データが存在すれば投稿 | 通常ログ |
| シーズン終了日の翌日以降 | 順位取得・投稿をスキップ | 正常終了（ログ記録のみ） |
| 日程API・通信の失敗（シーズン中の可能性あり） | 順位取得・投稿処理を継続 | エラーログ記録・メール通知 |
| 日程API・通信の失敗（シーズン外と判断可能） | 順位取得・投稿をスキップ | 警告ログ記録・正常終了（通知なし） |
| 順位データが空 | 投稿をスキップ | 正常終了（日程を取得できずに順位を取得した開幕前の空データも同様） |

- 日程APIのHTTPエラー・データ不正、通信障害・HTTPタイムアウトのみを回復対象とします。実装上の不具合や通常のキャンセルはそのまま伝播し、異常終了します。
- 日程情報は [MLB公式Stats API](https://statsapi.mlb.com/)（認証不要）から取得します。開幕日は `regularSeasonStartDate`、終了日は `regularSeasonEndDate` で、どちらも表示日とそのまま比べます。
- 対象年のシーズンIDで絞り込みを行い、対象データが存在しない・複数件ある場合と、開幕日・終了日が欠けている・対象年と異なる・開幕日が終了日より後の場合は、上の表の「日程API・通信の失敗」と同じく表示日の月で続行か見送りかを決めます。
- 判定ロジックの詳細は [SeasonCalendar](../TwitterMlbBot/Mlb/SeasonCalendar.cs) および [BotRunner](../TwitterMlbBot/BotRunner.cs) を参照してください。

## 順位表の作成と文面生成仕様

| 項目 | 仕様・処理内容 | 関連実装 |
| --- | --- | --- |
| 擬似チームの除外と球団の検証 | ・sportsdata.io から取得したデータから、All-Star用の擬似チーム（リーグ名と地区名が同一）を除外<br>・球団の重複、欠落、所属リーグ・地区の不整合がないかを検証<br>・グループの地区に絞り込む前に全30球団を検証し、対象外の地区のデータに不備があれば対象の地区も投稿しない（ワイルドカード順位も全地区のデータから算出） | [MlbApiClient.cs](../TwitterMlbBot/Mlb/MlbApiClient.cs)<br>（`ValidateTeamCoverage`） |
| 勝率・ゲーム差の算出 | ・APIが返す丸めた値は使わず、勝敗数から算出<br>・ゲーム差の基準は、地区順位では首位、ワイルドカード順位ではプレーオフ圏の最後の枠（ワイルドカード3位） | [TeamStanding.cs](../TwitterMlbBot/Mlb/TeamStanding.cs)<br>（`GamesBehind`） |
| 公式ハッシュタグの付与 | ・上位2チームに公式ハッシュタグとチーム名のハッシュタグを付与（両者が同じなら1つ）<br>・公式ハッシュタグはコード内の対応表で管理し、変更時は手動で更新 | [HashtagProvider.cs](../TwitterMlbBot/Composing/HashtagProvider.cs) |
| 文字数の数え方 | ・Xの重み付きの数え方（ラテン文字などは1、CJK文字・絵文字などは2）で数え、結合絵文字は実際より多めに数える<br>・上限を超えると判定しても、警告ログを出力して送信する（実際に超えていればX APIが拒否する） | [TweetContent.cs](../TwitterMlbBot/Composing/TweetContent.cs)<br>（`CharacterCount`） |

## 送信制御とエラーハンドリング

Xへの投稿は、応答を受け取れなくても投稿が済んでいる場合があるため、二重投稿を防ぐために自動で再送しません。

| 状況 | 動作仕様 |
| --- | --- |
| 複数ツイートの連続投稿 | 連続したリクエストによるレート制限・一時エラー（503）を避けるため、投稿の間に待つ（最後のツイートの後は待たない） |
| 一部のツイート送信失敗（HTTPエラー・通信障害・HTTPタイムアウト） | そのツイートのエラーを記録し、残りのツイートの送信を続ける |
| 送信処理の不具合・通常のキャンセル | 成功済みの投稿があっても例外をそのまま伝播し、残りの投稿を中止 |
| 全ツイート送信失敗 | `AllTweetsFailedException` を投げて異常終了し、CloudWatchアラームからSNSで通知 |

- 送信間隔の制御は [TwitterApiSender](../TwitterMlbBot/Twitter/TwitterApiSender.cs)、全体の実行制御は [BotRunner](../TwitterMlbBot/BotRunner.cs) を参照してください。
- Lambdaの自動再試行もインフラ設定で無効（0回）にしています。再実行の仕組みを入れる場合は、アプリケーション側で重複した投稿を除く仕組みが必要です。
- OAuth 1.0a 認証用のタイムスタンプは、時計の微小な進みによる認証エラーを防ぐため秒未満を切り捨てて生成します（[OAuth1](../TwitterMlbBot/Authorization/OAuth1.cs) 参照）。

## コンポーネント構成と責務

| ディレクトリ / クラス | 主な責務 |
| --- | --- |
| [Program.cs](../TwitterMlbBot/Program.cs) | アプリケーションのエントリポイント。起動引数の解析（[RunOptions.cs](../TwitterMlbBot/RunOptions.cs)）、依存オブジェクトの組み立て、外部APIで共有する `HttpClient` の保持 |
| [BotRunner.cs](../TwitterMlbBot/BotRunner.cs) | 実行フローの制御。日程判定、順位取得、文面生成、投稿実行、およびエラーハンドリングの統括 |
| [Mlb/](../TwitterMlbBot/Mlb/) | 外部API（Stats API、sportsdata.io）との通信、データパース、球団構成検証、地区・ワイルドカード順位表のモデル |
| [TeamStanding.cs](../TwitterMlbBot/Mlb/TeamStanding.cs) | 球団成績データモデル。勝率・ゲーム差の計算と順位付けの規則 |
| [Composing/](../TwitterMlbBot/Composing/) | 投稿文面の組み立て、ハッシュタグ付与、文字数カウント |
| [Twitter/](../TwitterMlbBot/Twitter/) | X API への投稿クライアント（実投稿用およびドライラン用） |

日程・順位の取得元と投稿先はinterfaceで差し替えられるため、外部と通信せずにテストできます。

### 起動から実行までの流れ

```mermaid
flowchart LR
    F["Function<br>AWS Lambda エントリポイント<br>（EventBridge Schedulerから起動）"] --> P["Program.Main<br>起動オプション解析 & 依存オブジェクトの組み立て"]
    P --> R["BotRunner.RunAsync<br>全体の実行制御"]
    R -->|① 日程確認| Cal["ISeasonCalendarProvider<br>（MLB公式 Stats API）"]
    R -->|② 順位取得| Std["IStandingsProvider<br>（sportsdata.io API）"]
    R -->|③ 文面生成| Comp["TweetComposer<br>（順位表・ハッシュタグ）"]
    R -->|④ ツイート送信| Send["ITweetSender<br>（X API / ドライラン）"]

    click F "../TwitterMlbBotExecution/src/TwitterMlbBotExecution/Function.cs"
    click P "../TwitterMlbBot/Program.cs"
    click R "../TwitterMlbBot/BotRunner.cs"
```

### 日程と順位の取得

`BotRunner` が各取得元を呼び出し、取得元は外部APIの応答をモデルへ変換・検証します。

```mermaid
flowchart LR
    subgraph Caller["実行制御"]
        BR1["BotRunner<br>(RunAsync)"]
    end

    subgraph Calendar["日程取得 & 開幕前・終了後の判定"]
        ISC["ISeasonCalendarProvider<br>日程取得インターフェース"] -->|実装| MSC["MlbStatsApiClient<br>MLB公式 API (statsapi.mlb.com)"]
        MSC -->|取得結果| SC["SeasonCalendar<br>日程データモデル (開幕前・終了後の判定)"]
    end

    subgraph Standings["順位取得"]
        ISP["IStandingsProvider<br>順位取得インターフェース"] -->|実装| MAC["MlbApiClient<br>sportsdata.io APIクライアント"]
        MAC -->|取得結果| TS["TeamStanding<br>成績モデル (勝率・ゲーム差計算)"]
    end

    BR1 -->|① 日程確認| ISC
    SC -.->|判定結果| BR1
    BR1 -->|② 順位取得| ISP
    TS -.->|全チームの成績一覧| BR1

    click BR1 "../TwitterMlbBot/BotRunner.cs"
    click ISC "../TwitterMlbBot/Mlb/ISeasonCalendarProvider.cs"
    click MSC "../TwitterMlbBot/Mlb/MlbStatsApiClient.cs"
    click SC "../TwitterMlbBot/Mlb/SeasonCalendar.cs"
    click ISP "../TwitterMlbBot/Mlb/IStandingsProvider.cs"
    click MAC "../TwitterMlbBot/Mlb/MlbApiClient.cs"
    click TS "../TwitterMlbBot/Mlb/TeamStanding.cs"
```

### 文面生成と投稿

`BotRunner` が全チームの成績を `TweetComposer` に渡し、`TweetComposer` が地区・ワイルドカードの順位表を作って文面を組み立てます。`BotRunner` はその文面を `ITweetSender` に渡して送信します。送信先を `TwitterApiSender` と `DryRunTweetSender` で切り替え、Xへの実投稿とローカルのドライラン（コンソール出力）で同じ処理を通します。

```mermaid
flowchart LR
    subgraph Caller["実行制御"]
        BR2["BotRunner<br>(RunAsync)"]
    end

    subgraph Composer["文面生成"]
        C["TweetComposer<br>投稿種別・時期判定・文面生成"] -->|順位表を作成| DS["DivisionStanding / WildCardStanding<br>地区・ワイルドカード順位表"]
        C -->|タグ取得| H["HashtagProvider<br>公式ハッシュタグ対応表"]
        C -->|文面生成| T["TweetContent<br>投稿モデル (文字数超過判定)"]
    end

    subgraph Sender["送信処理"]
        I["ITweetSender<br>送信インターフェース"]
        I -->|実投稿| X["TwitterApiSender<br>X API v2 送信クライアント"]
        X -->|OAuth 1.0a署名| A["OAuth1"]
        I -->|ドライラン| D["DryRunTweetSender<br>コンソール出力"]
    end

    BR2 -->|③ 順位データを渡して文面生成| C
    T -.->|生成されたツイート一覧| BR2
    BR2 -->|④ ツイート送信| I

    click BR2 "../TwitterMlbBot/BotRunner.cs"
    click C "../TwitterMlbBot/Composing/TweetComposer.cs"
    click DS "../TwitterMlbBot/Mlb/"
    click H "../TwitterMlbBot/Composing/HashtagProvider.cs"
    click T "../TwitterMlbBot/Composing/TweetContent.cs"
    click I "../TwitterMlbBot/Twitter/ITweetSender.cs"
    click X "../TwitterMlbBot/Twitter/TwitterApiSender.cs"
    click A "../TwitterMlbBot/Authorization/OAuth1.cs"
    click D "../TwitterMlbBot/Twitter/DryRunTweetSender.cs"
```

## 正常系・例外系の実行シーケンス

外部APIへの通信には共通の [ApiHttpClientFactory](../TwitterMlbBot/ApiHttpClientFactory.cs) を使い、転送禁止・タイムアウト・応答サイズ上限を適用します。

処理の流れと失敗したときの動作を、3つの段階に分けて示します。

### 1. 起動・初期化シーケンス

起動引数と投稿グループを検証し、必須の環境変数を確かめてから、依存するオブジェクトを組み立てます。

```mermaid
sequenceDiagram
    autonumber
    actor Entry as 起動元（Lambda / CLI）
    participant P as Program / RunOptions
    participant B as BotRunner

    Note over Entry,P: Lambdaはイベントからgroupを渡し、CLIは起動引数を渡す
    Entry->>P: Main(args)
    P->>P: 引数・投稿グループ・対象年を検証<br/>各グループの現地前日を表示日に決定
    break 引数不正・通常実行のグループ未指定
        P-->>Entry: ArgumentException で異常終了
    end

    P->>P: 必須環境変数を確認し、依存先を組み立てる
    Note over P: 通常実行: MLB APIキー + X API認証情報を要求<br/>ドライラン: MLB APIキーのみ要求（DryRunTweetSenderを選択）
    break 必須環境変数が未設定・空文字
        P-->>Entry: InvalidOperationException で異常終了
    end

    loop 実行グループごと（通常は1グループ、グループ未指定のドライランでは3グループ順次）
        P->>B: RunAsync(年・表示日・グループ)
        Note over B: 【次フェーズ: 2. 日程確認・順位取得・文面生成へ】
        B-->>P: グループ処理の完了（または例外伝播）
    end
    P-->>Entry: 正常終了
```

### 2. 日程確認・順位取得・文面生成シーケンス

`BotRunner` がシーズン日程から投稿するかを判定し、順位データを取得・検証して文面を作ります。

```mermaid
sequenceDiagram
    autonumber
    participant P as Program
    participant B as BotRunner
    participant C as MlbStatsApiClient
    participant S as MlbApiClient
    participant T as TweetComposer
    participant API as 外部API

    Note over P,B: 【前フェーズから】グループごとの実行制御
    P->>B: RunAsync(年・表示日・グループ)

    Note over B,C: ① シーズン日程の確認と判定
    B->>C: GetSeasonCalendarAsync(年)
    C->>API: Stats APIへ日程を要求
    API-->>C: HTTP応答、または通信例外
    C->>C: 成功応答ならJSON解析・対象シーズン・開幕日・終了日を検証
    Note over C: HTTP不成功・JSON不正・開幕日や終了日の欠落等はMlbApiException
    break 日程取得処理の不具合・通常のキャンセル
        C-->>B: 想定したAPI・通信失敗以外の例外
        B-->>P: 元の例外をそのまま伝播
    end
    alt 日程取得・検証が成功
        C-->>B: SeasonCalendar
        B->>B: 表示日が開幕日より前か終了日より後なら「スキップ判定」<br/>開幕日から終了日までなら「続行判定」
    else 日程API・通信の失敗（HTTPタイムアウト含む）
        C-->>B: 例外
        Note over B: MlbApiException・通信障害・HTTPタイムアウトだけを捕捉
        alt 表示日が11〜2月（シーズン外見込み）
            B->>B: 元の例外を警告ログに残し「スキップ判定」
        else 表示日が3〜10月（シーズン中見込み）
            B->>B: 元の例外をエラーログに残し「続行判定」
        end
    end

    alt スキップ判定
        B-->>P: 投稿せずグループ処理を正常終了
    else 続行判定
        Note over B,S: ② 順位データの取得と球団検証
        B->>S: GetStandingsAsync(年)
        S->>API: sportsdata.ioへ順位を要求（キーはヘッダー）
        API-->>S: HTTP応答、または通信例外
        S->>S: 成功応答ならParseStandings（年・応答）
        Note over S: JSON解析 → null要素拒否 → 擬似チーム除外<br/>勝敗確認 → TeamStanding生成 → 球団重複・30球団構成検証
        break 順位の取得・解析・検証が失敗
            Note over S: HTTP不成功はMlbApiException<br/>JSON不正・勝敗欠落・構成不正はInvalidOperationException<br/>チーム名等の空欄・負の勝敗はArgumentException
            S-->>B: 例外（取得側で包み直さず伝播）
            B-->>P: 例外をそのまま伝播
        end
        S-->>B: 読み取り専用のチーム成績一覧

        Note over B,T: ③ 文面生成
        B->>T: ComposeTweets(全成績・表示日・グループ)
        T->>T: 地区別に順位・ゲーム差を算出し、対象地区の文面を生成<br/>公式ハッシュタグを付与
        opt Westグループ かつ 表示日が8月以降
            T->>T: ワイルドカード順位の文面を追加
        end
        T-->>B: 読み取り専用の投稿文面一覧 (tweets)

        alt 文面が0件（空順位）
            B->>B: 投稿しない旨を通常ログに記録
            B-->>P: グループ処理を正常終了
        else 文面が1件以上
            Note over B: 【次フェーズ: 3. ツイート送信・エラーハンドリングへ】
            B-->>P: 送信結果（1件以上成功で正常終了 / 全件失敗でAllTweetsFailedException）
        end
    end
```

### 3. ツイート送信・エラーハンドリングシーケンス

文面を1件ずつ順に送信します。各状況での動作は [送信制御とエラーハンドリング](#送信制御とエラーハンドリング) の表のとおりです。

```mermaid
sequenceDiagram
    autonumber
    participant P as Program
    participant B as BotRunner
    participant X as ITweetSender (TwitterApiSender / DryRun)
    participant API as X API (Twitter)

    Note over B: 【前フェーズから】文面一覧 (tweets) を受け取り送信開始

    loop 文面を順に処理
        opt Xの数え方（英字は1、日本語・絵文字は2）で文字数上限を超える可能性
            B->>B: 警告ログを記録（送信は試みる）
        end
        B->>X: TrySendAsyncからSendAsyncを呼ぶ
        alt ドライラン (DryRunTweetSender)
            X->>X: 文面と文字数をコンソール出力（外部通信なし）
            X-->>B: 送信成功 (true)
            B->>B: 成功件数を加算
        else 通常投稿 (TwitterApiSender)
            opt 2件目以降の送信
                X->>X: 連続リクエストによるレート制限回避のため待機
            end
            X->>X: OAuth 1.0a 署名・JSON本文を生成
            X->>API: POST /2/tweets
            API-->>X: HTTP応答、または通信例外

            break 送信処理の不具合・通常のキャンセル（署名生成・出力など）
                X-->>B: 想定した通信障害以外の例外
                B-->>P: 元の例外をそのまま伝播
            end

            alt 通信障害・HTTPタイムアウト
                X-->>B: 例外
                B->>B: 元の例外をエラーログに残し、1件失敗とする
            else X APIがHTTP不成功応答を返却
                X->>X: 応答コードを警告ログに記録（本文は残さない）
                X-->>B: false（1件失敗）
            else X APIがHTTP成功応答 (201)
                X-->>B: true
                B->>B: 成功件数を加算
            end
        end
        Note over B,API: 失敗した文面は再送せず、残りの文面へ進む（投稿完了済みの可能性があるため）
    end

    B->>B: 成功件数と総件数を通常ログに記録
    alt 成功が0件（全ツイート失敗）
        B-->>P: AllTweetsFailedException をスローして異常終了
    else 1件以上成功
        B-->>P: グループ処理を正常終了
    end
```

図中の捕捉箇所以外で発生した例外（タイムゾーンの取得・文面生成など）は、`Program`・`Function` でも捕捉せず異常終了します。日程取得と1件の送信では回復対象の例外だけを捕捉します。HTTPタイムアウトは内部例外が `TimeoutException` の `OperationCanceledException` で判別し、通常のキャンセルは伝播させます。Lambdaでは異常終了がエラーメトリクス、エラーログがログ監視の対象となり、通知は [運用設定](../infra/README.md) に従います。
