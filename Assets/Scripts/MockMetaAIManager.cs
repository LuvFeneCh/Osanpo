using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Networking;
using TMPro;
using System.Text;

public class MockMetaAIManager : MonoBehaviour
{
    public enum ExperimentMode
    {
        MultiAgentAI,    // 提案手法：マルチエージェントDDA（記憶・計画・行動）
        SimpleRuleDDA,   // 比較手法1：単純ルールベースDDA（クリア+10% / ミス-10%）
        FixedDifficulty  // 比較手法2：難易度固定（50%固定）
    }

    public enum SessionPhase
    {
        Title,           // 被験者ID・パターン選択画面
        Practice,        // 操作練習用ステージ（通信・集計なし）
        Countdown,       // モード変更ごとの初回カウントダウン（操作停止）
        Playing,         // 本番プレイ中
        SessionFinished, // 1モード終了・アンケート回答待機中
        AllFinished      // 全モード終了
    }

    // カウンターバランス6パターン（被験者6名単位でローテーション）
    private static readonly ExperimentMode[][] CounterbalancePatterns = new ExperimentMode[][]
    {
        new[] { ExperimentMode.FixedDifficulty, ExperimentMode.SimpleRuleDDA, ExperimentMode.MultiAgentAI }, // Pattern 1
        new[] { ExperimentMode.SimpleRuleDDA, ExperimentMode.MultiAgentAI, ExperimentMode.FixedDifficulty }, // Pattern 2
        new[] { ExperimentMode.MultiAgentAI, ExperimentMode.FixedDifficulty, ExperimentMode.SimpleRuleDDA }, // Pattern 3
        new[] { ExperimentMode.FixedDifficulty, ExperimentMode.MultiAgentAI, ExperimentMode.SimpleRuleDDA }, // Pattern 4
        new[] { ExperimentMode.SimpleRuleDDA, ExperimentMode.FixedDifficulty, ExperimentMode.MultiAgentAI }, // Pattern 5
        new[] { ExperimentMode.MultiAgentAI, ExperimentMode.SimpleRuleDDA, ExperimentMode.FixedDifficulty }, // Pattern 6
    };

    [System.Serializable]
    public class LogData
    {
        public string participantId;
        public int playOrder;
        public string experimentMode;
        public float survivalTime;
        public int missCount;
        public float currentProbability;
        public float presetNextProbability;
        public int jumpCount;
        public float leftInputTime;
        public float rightInputTime;
        public int reachedPieceCount;
        public string deathPieceType;
        public bool isCleared;
        public int staminaDepletedCount;
        public float totalDashTime;
    }

    [System.Serializable]
    public class ResetMemoryData
    {
        public string participantId;
    }

    [System.Serializable]
    public class ResponseData
    {
        public float newProbability;
        public string message;
    }

    [Header("被験者・実験モード設定")]
    public string participantId = "P01";
    public bool useCounterbalancePattern = true; // trueで3モードを順番に自動進行
    [Range(1, 6)]
    public int counterbalancePattern = 1;        // 1〜6の割り当てパターン
    [Range(1, 3)]
    public int playOrder = 1;                    // 自動進行オフ時の手動順序
    public ExperimentMode experimentMode = ExperimentMode.MultiAgentAI;
    public float fixedProbability = 0.5f;
    public float ruleStepDelta = 0.10f;
    public bool showGmTextInBaseline = false;

    [Header("実験進行オプション")]
    public bool enableTitleScreen = true;        // falseにするとTitleを飛ばして開始
    public bool enablePracticeStage = true;      // falseにすると練習を飛ばして本番開始
    public int countdownSeconds = 3;             // 各モード初回のカウントダウン秒数
    public int targetClearCount = 8;

    [Header("通信設定")]
    public string serverUrl = "http://127.0.0.1:5000/api/evaluate";

    [Header("プレイヤー公開用UI設定")]
    public TextMeshProUGUI clearProgressText;
    public TextMeshProUGUI playTimeText;
    public TextMeshProUGUI gmText;
    public TextMeshProUGUI goalText;

    [Header("タイトル画面UI設定")]
    public GameObject titlePanel;                // ID入力・パターン選択・開始ボタンを入れたPanel
    public TMP_InputField participantIdInput;    // 被験者ID入力欄
    public TMP_Dropdown patternDropdown;         // パターン1〜6選択ドロップダウン（選択肢は自動設定）
    public TextMeshProUGUI titleErrorText;       // 未入力時のエラー表示用テキスト

    [Header("追加UI設定（練習・カウントダウン・アンケート待機）")]
    public GameObject practicePanel;             // 操作説明＋「本番開始」ボタンを入れたPanel
    public GameObject practiceClearPanel;        // 練習ゴール時のPanel（「もう一度練習」「本番開始」ボタン）
    public TextMeshProUGUI countdownText;        // 画面中央の「3 / 2 / 1 / START!」表示用
    public GameObject sessionEndPanel;           // モードクリア後のアンケート待機Panel
    public TextMeshProUGUI sessionEndInfoText;   // アンケート案内・ゲーム記号表示用
    public GameObject nextSessionButtonObject;   // sessionEndPanel内の「次のゲームを開始」ボタン

    [Header("デバッグ用UI・キー設定")]
    public TextMeshProUGUI debugText;
    public bool showDebugUI = true;              // 配布・本番実験時はfalseにする（Hキーでも切替可）
    public bool enableDebugKeys = false;         // trueにするとT/Eキーでの即死テストが有効

    [Header("地形ピース（Prefab）の登録")]
    public GameObject startPrefab;
    public GameObject[] practicePieces;          // 練習用に固定順で並べるピース（空なら自動生成）
    public GameObject[] reliefPieces;
    public GameObject[] trialPieces;
    public GameObject goalPrefab;

    [Header("プレイヤー連動生成の設定")]
    public Transform player;
    public float pieceWidth = 5.0f;
    public float spawnDistance = 15.0f;
    public float spawnY = -3.0f;
    public int piecesToGoal = 20;

    private float nextSpawnX = 0f;
    private int currentPieceCount = 0;
    private bool isGoalSpawned = false;

    private Vector3 playerStartPos;
    private PlayerController playerController;
    private Rigidbody2D playerRb;
    private List<GameObject> spawnedPieces = new List<GameObject>();
    private List<(float xPos, string type)> pieceHistory = new List<(float, string)>();

    // --- 進行状態・内部パラメータ ---
    private SessionPhase currentPhase = SessionPhase.Title;
    private float trialProbability = 0.5f;
    private float currentSurvivalTime = 0f;
    private int totalMissCount = 0;
    private int currentClearCount = 0;
    private int consecutiveHoleCount = 0;
    private bool isPlaying = false;
    private bool isThinking = false;
    private int sessionGeneration = 0;           // 遅延レスポンスの誤反映防止用
    private Coroutine countdownCoroutine;
    private Coroutine goalWaitCoroutine;

    // --- 行動分析用ログ変数 ---
    private float currentLeftTime = 0f;
    private float currentRightTime = 0f;

    void Start()
    {
        if (player != null)
        {
            playerStartPos = player.position;
            playerController = player.GetComponent<PlayerController>();
            playerRb = player.GetComponent<Rigidbody2D>();
        }

        // タイトルUIの入力変更でエラーメッセージを自動消去する
        if (participantIdInput != null)
        {
            participantIdInput.onValueChanged.AddListener(OnTitleInputChanged);
        }
        if (patternDropdown != null)
        {
            patternDropdown.onValueChanged.AddListener(OnTitleDropdownChanged);
        }

        if (debugText != null) debugText.gameObject.SetActive(showDebugUI);
        HideAllSessionPanels();

        if (enableTitleScreen)
        {
            ShowTitleScreen();
            return;
        }

        if (useCounterbalancePattern)
        {
            int idx = Mathf.Clamp(counterbalancePattern - 1, 0, CounterbalancePatterns.Length - 1);
            playOrder = 1;
            experimentMode = CounterbalancePatterns[idx][0];
        }

        if (enablePracticeStage)
        {
            StartPracticeStage();
        }
        else
        {
            StartModeWithCountdown(resetMemoryOnServer: true);
        }
    }

    void OnDestroy()
    {
        if (participantIdInput != null)
        {
            participantIdInput.onValueChanged.RemoveListener(OnTitleInputChanged);
        }
        if (patternDropdown != null)
        {
            patternDropdown.onValueChanged.RemoveListener(OnTitleDropdownChanged);
        }
    }

    void Update()
    {
        // ID入力中に「H」を押してもデバッグ表示が切り替わらないよう制御
        if (currentPhase != SessionPhase.Title && Input.GetKeyDown(KeyCode.H))
        {
            showDebugUI = !showDebugUI;
            if (debugText != null) debugText.gameObject.SetActive(showDebugUI);
        }

        if (currentPhase == SessionPhase.Title)
        {
            return;
        }

        // 全セッション完了後のみ、リセット用のPキーを有効化
        if (currentPhase == SessionPhase.AllFinished)
        {
            if (Input.GetKeyDown(KeyCode.P))
            {
                RestartFullExperiment();
            }
            return;
        }

        // 練習中はタイマーやログ計測を行わず、死亡・ゴール判定だけ処理する
        if (currentPhase == SessionPhase.Practice)
        {
            return;
        }

        // 本番プレイ中のみ計測・地形生成を実行
        if (currentPhase == SessionPhase.Playing && isPlaying)
        {
            currentSurvivalTime += Time.deltaTime;
            RecordPlayerInputs();
            UpdatePlayTimeUI();
            UpdateDebugDisplay();

            if (enableDebugKeys)
            {
                if (Input.GetKeyDown(KeyCode.T))
                {
                    currentSurvivalTime = 1.5f;
                    OnPlayerDeath();
                }
                if (Input.GetKeyDown(KeyCode.E))
                {
                    currentSurvivalTime = 12.0f;
                    OnPlayerDeath();
                }
            }

            if (player != null && (player.position.x + spawnDistance) > nextSpawnX)
            {
                SpawnNextPiece();
            }
        }
    }

    // =========================================================
    // タイトル画面関連（被験者ID入力・パターン1〜6選択）
    // =========================================================
    public void ShowTitleScreen()
    {
        StopActiveCoroutines();
        HideAllSessionPanels();

        sessionGeneration++;
        isThinking = false;
        isPlaying = false;
        currentPhase = SessionPhase.Title;

        SetupTitleDropdown();

        if (participantIdInput != null)
        {
            participantIdInput.text = "";
        }
        SetTitleError("");

        // 背景に初期足場を置いた状態で操作を止めておく
        ResetTerrain(startImmediately: false);

        if (gmText != null) gmText.text = "";
        if (clearProgressText != null) clearProgressText.text = "-";
        if (playTimeText != null) playTimeText.text = "--:--";

        if (titlePanel != null)
        {
            titlePanel.SetActive(true);
        }
        else
        {
            Debug.LogWarning("titlePanel が Inspector に設定されていません。");
        }

        UpdateDebugDisplay();
    }

    private void SetupTitleDropdown()
    {
        if (patternDropdown == null) return;

        patternDropdown.ClearOptions();
        List<string> options = new List<string>
        {
            "選択してください",
            "パターン1",
            "パターン2",
            "パターン3",
            "パターン4",
            "パターン5",
            "パターン6"
        };
        patternDropdown.AddOptions(options);
        patternDropdown.value = 0;
        patternDropdown.RefreshShownValue();
    }

    private void OnTitleInputChanged(string _)
    {
        if (!string.IsNullOrEmpty(GetCurrentTitleError()))
        {
            SetTitleError("");
        }
    }

    private void OnTitleDropdownChanged(int _)
    {
        if (!string.IsNullOrEmpty(GetCurrentTitleError()))
        {
            SetTitleError("");
        }
    }

    private void SetTitleError(string message)
    {
        if (titleErrorText != null)
        {
            titleErrorText.text = message;
            titleErrorText.gameObject.SetActive(!string.IsNullOrEmpty(message));
        }
    }

    private string GetCurrentTitleError()
    {
        return titleErrorText != null ? titleErrorText.text : "";
    }

    // タイトル画面の「スタート」ボタンのOnClickから呼ぶ
    public void ConfirmTitleAndStart()
    {
        if (currentPhase != SessionPhase.Title) return;

        // 1. 被験者IDのバリデーション
        if (participantIdInput != null)
        {
            string trimmedId = (participantIdInput.text ?? "").Trim();
            if (string.IsNullOrEmpty(trimmedId))
            {
                SetTitleError("被験者IDを入力してください。");
                participantIdInput.ActivateInputField();
                return;
            }
            if (trimmedId.Contains(",") || trimmedId.Contains("\n") || trimmedId.Contains("\r"))
            {
                SetTitleError("被験者IDにカンマや改行は使えません。");
                participantIdInput.ActivateInputField();
                return;
            }
            participantId = trimmedId;
        }
        else
        {
            Debug.LogWarning("participantIdInput が未設定のため、Inspectorの participantId を使用します。");
        }

        // 2. パターン番号（1〜6）のバリデーション
        if (patternDropdown != null)
        {
            int selected = patternDropdown.value;
            if (selected < 1 || selected > CounterbalancePatterns.Length)
            {
                SetTitleError("パターン番号（パターン1〜6）を選択してください。");
                return;
            }
            useCounterbalancePattern = true;
            counterbalancePattern = selected;
        }
        else
        {
            Debug.LogWarning("patternDropdown が未設定のため、Inspectorのパターン設定を使用します。");
        }

        SetTitleError("");

        if (useCounterbalancePattern)
        {
            int idx = Mathf.Clamp(counterbalancePattern - 1, 0, CounterbalancePatterns.Length - 1);
            playOrder = 1;
            experimentMode = CounterbalancePatterns[idx][0];
        }

        if (enablePracticeStage)
        {
            StartPracticeStage();
        }
        else
        {
            StartModeWithCountdown(resetMemoryOnServer: true);
        }
    }

    // =========================================================
    // 練習ステージ関連（ButtonのOnClickからも呼ぶ）
    // =========================================================
    public void StartPracticeStage()
    {
        StopActiveCoroutines();
        HideAllSessionPanels();

        sessionGeneration++;
        isThinking = false;

        currentPhase = SessionPhase.Practice;
        isPlaying = false;

        if (gmText != null) gmText.text = "";
        if (clearProgressText != null) clearProgressText.text = "練習中";
        if (playTimeText != null) playTimeText.text = "--:--";
        if (practicePanel != null) practicePanel.SetActive(true);

        BuildPracticeCourse();
        UpdateDebugDisplay();
    }

    // 「もう一度練習する」ボタン用
    public void RetryPracticeStage()
    {
        StartPracticeStage();
    }

    // 「練習を終えて本番を開始する」ボタン用
    public void StartExperimentFromPractice()
    {
        if (useCounterbalancePattern)
        {
            int idx = Mathf.Clamp(counterbalancePattern - 1, 0, CounterbalancePatterns.Length - 1);
            playOrder = 1;
            experimentMode = CounterbalancePatterns[idx][0];
        }
        StartModeWithCountdown(resetMemoryOnServer: true);
    }

    private void BuildPracticeCourse()
    {
        ClearSpawnedPieces();
        ResetPlayerToStart();

        nextSpawnX = playerStartPos.x;
        currentPieceCount = 0;
        isGoalSpawned = false;

        if (startPrefab != null)
        {
            PlacePiece(startPrefab, "Start");
        }

        if (practicePieces != null && practicePieces.Length > 0)
        {
            foreach (GameObject p in practicePieces)
            {
                if (p != null) PlacePiece(p, "Practice");
            }
        }
        else
        {
            for (int i = 0; i < 2; i++)
            {
                if (reliefPieces != null && reliefPieces.Length > 0)
                    PlacePiece(reliefPieces[i % reliefPieces.Length], "Practice");
            }
            if (trialPieces != null && trialPieces.Length > 0)
                PlacePiece(trialPieces[0], "Practice");
            if (reliefPieces != null && reliefPieces.Length > 0)
                PlacePiece(reliefPieces[0], "Practice");
            if (trialPieces != null && trialPieces.Length > 1)
                PlacePiece(trialPieces[1], "Practice");
            if (reliefPieces != null && reliefPieces.Length > 0)
                PlacePiece(reliefPieces[0], "Practice");
        }

        if (goalPrefab != null)
        {
            PlacePiece(goalPrefab, "Goal");
            isGoalSpawned = true;
        }

        SetPlayerControlEnabled(true);
        isPlaying = true;
    }

    // =========================================================
    // モード開始・初回カウントダウン・次モード進行
    // =========================================================
    private void StartModeWithCountdown(bool resetMemoryOnServer)
    {
        StopActiveCoroutines();
        HideAllSessionPanels();

        sessionGeneration++;
        isThinking = false;

        currentClearCount = 0;
        totalMissCount = 0;
        trialProbability = (experimentMode == ExperimentMode.FixedDifficulty) ? fixedProbability : 0.5f;

        if (gmText != null) gmText.text = "";
        UpdatePublicClearUI();
        ResetTerrain(startImmediately: false);
        UpdateDebugDisplay();

        if (resetMemoryOnServer)
        {
            StartCoroutine(SendResetMemoryToServer());
        }

        countdownCoroutine = StartCoroutine(CountdownRoutine());
    }

    private IEnumerator CountdownRoutine()
    {
        currentPhase = SessionPhase.Countdown;
        isPlaying = false;
        SetPlayerControlEnabled(false);

        for (int i = countdownSeconds; i >= 1; i--)
        {
            if (countdownText != null)
            {
                countdownText.text = i.ToString();
                countdownText.gameObject.SetActive(true);
            }
            yield return new WaitForSeconds(1.0f);
        }

        if (countdownText != null)
        {
            countdownText.text = "START!";
            countdownText.gameObject.SetActive(true);
        }

        currentPhase = SessionPhase.Playing;
        isPlaying = true;
        SetPlayerControlEnabled(true);
        UpdateDebugDisplay();

        yield return new WaitForSeconds(0.6f);
        if (countdownText != null)
        {
            countdownText.gameObject.SetActive(false);
        }
        countdownCoroutine = null;
    }

    // アンケート回答後の「次のゲームを開始」ボタン用
    public void StartNextSessionAfterSurvey()
    {
        if (currentPhase != SessionPhase.SessionFinished) return;
        if (!useCounterbalancePattern) return;

        int idx = Mathf.Clamp(counterbalancePattern - 1, 0, CounterbalancePatterns.Length - 1);
        if (playOrder >= CounterbalancePatterns[idx].Length) return;

        playOrder++;
        experimentMode = CounterbalancePatterns[idx][playOrder - 1];
        StartModeWithCountdown(resetMemoryOnServer: true);
    }

    private void EnterSessionFinishedState()
    {
        StopActiveCoroutines();
        isPlaying = false;
        SetPlayerControlEnabled(false);

        sessionGeneration++;
        isThinking = false;

        int totalModes = useCounterbalancePattern ? CounterbalancePatterns[0].Length : 1;
        bool hasNext = useCounterbalancePattern && (playOrder < totalModes);

        currentPhase = hasNext ? SessionPhase.SessionFinished : SessionPhase.AllFinished;

        string anonLabel = GetAnonymousLabel(experimentMode);
        string messageText;

        if (hasNext)
        {
            messageText =
                $"第{playOrder}セッション終了！（全{totalModes}セッション）\n\n" +
                $"いったんアンケートに回答してください。\n" +
                $"被験者ID: {participantId} / 順番: {playOrder}番目 / ゲーム記号: {anonLabel}\n\n" +
                $"回答が終わったら、下のボタンで次のゲームを開始してください。";
        }
        else
        {
            messageText =
                $"第{playOrder}セッション終了！（全セッション完了）\n\n" +
                $"最後にこのセッションのアンケートと、\n総合アンケートに回答してください。\n" +
                $"被験者ID: {participantId} / 順番: {playOrder}番目 / ゲーム記号: {anonLabel}\n\n" +
                $"ご協力ありがとうございました！";
        }

        if (sessionEndPanel != null)
        {
            sessionEndPanel.SetActive(true);
            if (sessionEndInfoText != null) sessionEndInfoText.text = messageText;
            if (nextSessionButtonObject != null) nextSessionButtonObject.SetActive(hasNext);
        }
        else if (goalText != null)
        {
            goalText.text = messageText;
            goalText.gameObject.SetActive(true);
        }

        UpdateDebugDisplay();
    }

    // 実験者側の対応表と揃える匿名記号（モード名は被験者に見せない）
    private string GetAnonymousLabel(ExperimentMode mode)
    {
        switch (mode)
        {
            case ExperimentMode.FixedDifficulty: return "ゲームA";
            case ExperimentMode.SimpleRuleDDA: return "ゲームB";
            case ExperimentMode.MultiAgentAI: return "ゲームC";
            default: return "ゲーム?";
        }
    }

    // =========================================================
    // 死亡・ゴール処理
    // =========================================================
    public void OnPlayerDeath()
    {
        if (!isPlaying) return;

        if (currentPhase == SessionPhase.Practice)
        {
            BuildPracticeCourse();
            return;
        }

        if (currentPhase != SessionPhase.Playing) return;

        isPlaying = false;
        totalMissCount++;

        var locInfo = AnalyzePlayerLocation();
        int jumps = playerController != null ? playerController.totalJumpCount : 0;
        int depleted = playerController != null ? playerController.staminaDepletedCount : 0;
        float dashTime = playerController != null ? playerController.totalDashTime : 0f;

        float prevProb = trialProbability;
        float presetNextProb = CalculateBaselineNextProbability(false);

        if (experimentMode != ExperimentMode.MultiAgentAI)
        {
            trialProbability = presetNextProb;
            if (gmText != null)
            {
                gmText.text = showGmTextInBaseline ? "ドンマイ！もう一度挑戦しよう！" : "";
            }
            UpdateDebugDisplay();
        }

        if (!isThinking)
        {
            StartCoroutine(SendLogToServer(
                currentSurvivalTime,
                totalMissCount,
                prevProb,
                presetNextProb,
                jumps,
                currentLeftTime,
                currentRightTime,
                locInfo.reachedCount,
                locInfo.pieceType,
                false,
                depleted,
                dashTime
            ));
        }

        ResetTerrain(startImmediately: true);
    }

    public void OnPlayerGoal()
    {
        if (!isPlaying) return;

        if (currentPhase == SessionPhase.Practice)
        {
            isPlaying = false;
            SetPlayerControlEnabled(false);

            if (practicePanel != null)
            {
                practicePanel.SetActive(false);
            }

            if (practiceClearPanel != null)
            {
                practiceClearPanel.SetActive(true);
            }
            else if (goalText != null)
            {
                goalText.text = "練習クリア！\n「本番開始」ボタンで実験を始めてください。";
                goalText.gameObject.SetActive(true);
            }
            return;
        }

        if (currentPhase != SessionPhase.Playing) return;

        isPlaying = false;
        currentClearCount++;
        UpdatePublicClearUI();
        UpdatePlayTimeUI();

        int jumps = playerController != null ? playerController.totalJumpCount : 0;
        int depleted = playerController != null ? playerController.staminaDepletedCount : 0;
        float dashTime = playerController != null ? playerController.totalDashTime : 0f;

        float prevProb = trialProbability;
        float presetNextProb = CalculateBaselineNextProbability(true);

        if (experimentMode != ExperimentMode.MultiAgentAI)
        {
            trialProbability = presetNextProb;
            if (gmText != null)
            {
                gmText.text = showGmTextInBaseline ? "クリアおめでとう！次へ進もう！" : "";
            }
            UpdateDebugDisplay();
        }

        if (!isThinking)
        {
            StartCoroutine(SendLogToServer(
                currentSurvivalTime,
                totalMissCount,
                prevProb,
                presetNextProb,
                jumps,
                currentLeftTime,
                currentRightTime,
                piecesToGoal,
                "Clear",
                true,
                depleted,
                dashTime
            ));
        }

        currentSurvivalTime = 0f;

        if (currentClearCount >= targetClearCount)
        {
            EnterSessionFinishedState();
            return;
        }

        if (goalText != null)
        {
            goalText.text = $"STAGE CLEAR! ({currentClearCount}/{targetClearCount})";
            goalText.gameObject.SetActive(true);
        }
        goalWaitCoroutine = StartCoroutine(WaitAndResetForGoal());
    }

    // =========================================================
    // 入力・位置分析・サーバー通信
    // =========================================================
    private void RecordPlayerInputs()
    {
        float h = Input.GetAxisRaw("Horizontal");
        if (h < -0.1f) currentLeftTime += Time.deltaTime;
        else if (h > 0.1f) currentRightTime += Time.deltaTime;
    }

    private (int reachedCount, string pieceType) AnalyzePlayerLocation()
    {
        if (player == null || pieceHistory.Count == 0) return (0, "Unknown");

        float px = player.position.x;
        int reached = 0;
        string lastType = "Start";

        for (int i = 0; i < pieceHistory.Count; i++)
        {
            if (px >= pieceHistory[i].xPos - (pieceWidth * 0.5f))
            {
                reached = i + 1;
                lastType = pieceHistory[i].type;
            }
        }
        return (reached, lastType);
    }

    private float CalculateBaselineNextProbability(bool isCleared)
    {
        if (experimentMode == ExperimentMode.FixedDifficulty)
        {
            return fixedProbability;
        }
        else if (experimentMode == ExperimentMode.SimpleRuleDDA)
        {
            float delta = isCleared ? ruleStepDelta : -ruleStepDelta;
            return Mathf.Clamp(Mathf.Round((trialProbability + delta) * 100f) / 100f, 0.10f, 0.95f);
        }
        return trialProbability;
    }

    private IEnumerator SendLogToServer(float survivalTime, int missCount, float currentProb, float presetNextProb, int jumps, float leftTime, float rightTime, int reached, string pieceType, bool cleared, int depleted, float dashTime)
    {
        int requestGeneration = sessionGeneration;
        string requestParticipantId = participantId;
        int requestPlayOrder = playOrder;
        ExperimentMode requestMode = experimentMode;
        isThinking = true;

        LogData log = new LogData
        {
            participantId = requestParticipantId,
            playOrder = requestPlayOrder,
            experimentMode = requestMode.ToString(),
            survivalTime = survivalTime,
            missCount = missCount,
            currentProbability = currentProb,
            presetNextProbability = presetNextProb,
            jumpCount = jumps,
            leftInputTime = leftTime,
            rightInputTime = rightTime,
            reachedPieceCount = reached,
            deathPieceType = pieceType,
            isCleared = cleared,
            staminaDepletedCount = depleted,
            totalDashTime = dashTime
        };
        string jsonBody = JsonUtility.ToJson(log);

        using (UnityWebRequest request = new UnityWebRequest(serverUrl, "POST"))
        {
            request.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(jsonBody));
            request.downloadHandler = new DownloadHandlerBuffer();
            request.SetRequestHeader("Content-Type", "application/json");

            yield return request.SendWebRequest();

            if (request.result != UnityWebRequest.Result.Success)
            {
                Debug.LogError("サーバーとの通信エラー: " + request.error);
            }
            else if (requestGeneration == sessionGeneration
                     && currentPhase == SessionPhase.Playing
                     && requestMode == ExperimentMode.MultiAgentAI)
            {
                string responseText = request.downloadHandler.text;
                ResponseData response = JsonUtility.FromJson<ResponseData>(responseText);

                trialProbability = response.newProbability;
                if (gmText != null) gmText.text = response.message;
                UpdateDebugDisplay();
            }
        }

        if (requestGeneration == sessionGeneration)
        {
            isThinking = false;
        }
    }

    // participantId を含めてPython側の該当被験者の記憶だけをリセットする
    private IEnumerator SendResetMemoryToServer()
    {
        string targetParticipantId = participantId;
        string resetUrl = serverUrl.Replace("/api/evaluate", "/api/reset_memory");

        ResetMemoryData resetPayload = new ResetMemoryData
        {
            participantId = targetParticipantId
        };
        string jsonBody = JsonUtility.ToJson(resetPayload);

        using (UnityWebRequest request = new UnityWebRequest(resetUrl, "POST"))
        {
            request.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(jsonBody));
            request.downloadHandler = new DownloadHandlerBuffer();
            request.SetRequestHeader("Content-Type", "application/json");
            request.timeout = 3;

            yield return request.SendWebRequest();

            if (request.result == UnityWebRequest.Result.Success)
            {
                Debug.Log($"【システム通知】Pythonサーバー側の記憶（ID: {targetParticipantId}）をリセットしました。");
            }
            else
            {
                Debug.LogWarning($"Python側の記憶リセット通信に失敗しました（ID: {targetParticipantId}）: " + request.error);
            }
        }
    }

    // =========================================================
    // 地形生成・リセット・UI補助
    // =========================================================
    private void ResetTerrain(bool startImmediately)
    {
        isPlaying = false;
        ClearSpawnedPieces();
        ResetPlayerToStart();

        nextSpawnX = playerStartPos.x;
        currentPieceCount = 0;
        consecutiveHoleCount = 0;
        isGoalSpawned = false;

        if (startPrefab != null)
        {
            PlacePiece(startPrefab, "Start");
        }

        for (int i = 0; i < 3; i++)
        {
            SpawnNextPiece(forceSafe: true);
        }

        currentSurvivalTime = 0f;
        currentLeftTime = 0f;
        currentRightTime = 0f;
        UpdatePlayTimeUI();

        if (startImmediately)
        {
            SetPlayerControlEnabled(true);
            isPlaying = true;
        }
        else
        {
            SetPlayerControlEnabled(false);
        }
    }

    public void RestartFullExperiment()
    {
        if (enableTitleScreen)
        {
            ShowTitleScreen();
            return;
        }

        if (useCounterbalancePattern)
        {
            int idx = Mathf.Clamp(counterbalancePattern - 1, 0, CounterbalancePatterns.Length - 1);
            playOrder = 1;
            experimentMode = CounterbalancePatterns[idx][0];
        }

        if (enablePracticeStage)
        {
            StartPracticeStage();
        }
        else
        {
            StartModeWithCountdown(resetMemoryOnServer: true);
        }
    }

    private void ClearSpawnedPieces()
    {
        foreach (GameObject piece in spawnedPieces)
        {
            if (piece != null) Destroy(piece);
        }
        spawnedPieces.Clear();
        pieceHistory.Clear();
    }

    private void ResetPlayerToStart()
    {
        if (player == null) return;

        if (playerRb != null)
        {
            playerRb.simulated = true;
            playerRb.velocity = Vector2.zero;
        }
        player.position = playerStartPos;
        Physics2D.SyncTransforms();

        if (playerController != null)
        {
            playerController.RespawnReset();
        }
    }

    private void SetPlayerControlEnabled(bool enabled)
    {
        if (playerController != null)
        {
            playerController.enabled = enabled;
        }
        if (playerRb != null)
        {
            if (!enabled) playerRb.velocity = Vector2.zero;
            playerRb.simulated = enabled;
        }
    }

    private void PlacePiece(GameObject prefab, string typeLabel)
    {
        if (prefab == null) return;
        Vector3 spawnPos = new Vector3(nextSpawnX, spawnY, 0f);
        GameObject newPiece = Instantiate(prefab, spawnPos, Quaternion.identity);
        spawnedPieces.Add(newPiece);
        pieceHistory.Add((nextSpawnX, typeLabel));
        nextSpawnX += pieceWidth;
    }

    private bool IsHolePiece(GameObject prefab)
    {
        if (prefab == null) return false;
        return prefab.name.ToLower().Contains("piece_hole");
    }

    private void SpawnNextPiece(bool forceSafe = false)
    {
        if (isGoalSpawned) return;

        GameObject pieceToSpawn = null;
        string spawnedType = "Relief";

        if (currentPieceCount >= piecesToGoal && goalPrefab != null)
        {
            pieceToSpawn = goalPrefab;
            spawnedType = "Goal";
            isGoalSpawned = true;
            consecutiveHoleCount = 0;
        }
        else
        {
            float roll = Random.Range(0.0f, 1.0f);
            if (forceSafe || roll > trialProbability)
            {
                pieceToSpawn = reliefPieces[Random.Range(0, reliefPieces.Length)];
                spawnedType = "Relief";
                consecutiveHoleCount = 0;
            }
            else
            {
                if (consecutiveHoleCount >= 3)
                {
                    List<GameObject> nonHoleTrials = new List<GameObject>();
                    foreach (var p in trialPieces)
                    {
                        if (!IsHolePiece(p)) nonHoleTrials.Add(p);
                    }

                    if (nonHoleTrials.Count > 0)
                    {
                        pieceToSpawn = nonHoleTrials[Random.Range(0, nonHoleTrials.Count)];
                        spawnedType = "Trial";
                    }
                    else
                    {
                        pieceToSpawn = reliefPieces[Random.Range(0, reliefPieces.Length)];
                        spawnedType = "Relief";
                    }
                }
                else
                {
                    pieceToSpawn = trialPieces[Random.Range(0, trialPieces.Length)];
                    spawnedType = "Trial";
                }

                consecutiveHoleCount = IsHolePiece(pieceToSpawn) ? consecutiveHoleCount + 1 : 0;
            }
            currentPieceCount++;
        }

        if (pieceToSpawn != null)
        {
            PlacePiece(pieceToSpawn, spawnedType);
        }
    }

    private void HideAllSessionPanels()
    {
        if (titlePanel != null) titlePanel.SetActive(false);
        if (practicePanel != null) practicePanel.SetActive(false);
        if (practiceClearPanel != null) practiceClearPanel.SetActive(false);
        if (countdownText != null) countdownText.gameObject.SetActive(false);
        if (sessionEndPanel != null) sessionEndPanel.SetActive(false);
        if (goalText != null) goalText.gameObject.SetActive(false);
    }

    private void StopActiveCoroutines()
    {
        if (countdownCoroutine != null)
        {
            StopCoroutine(countdownCoroutine);
            countdownCoroutine = null;
        }
        if (goalWaitCoroutine != null)
        {
            StopCoroutine(goalWaitCoroutine);
            goalWaitCoroutine = null;
        }
    }

    private void UpdatePublicClearUI()
    {
        if (clearProgressText != null)
        {
            clearProgressText.text = $"{currentClearCount} / {targetClearCount}";
        }
    }

    private void UpdatePlayTimeUI()
    {
        if (playTimeText != null)
        {
            int minutes = Mathf.FloorToInt(currentSurvivalTime / 60f);
            int seconds = Mathf.FloorToInt(currentSurvivalTime % 60f);
            playTimeText.text = $"{minutes}:{seconds:00}";
        }
    }

    private void UpdateDebugDisplay()
    {
        if (debugText != null)
        {
            float reliefProb = 1.0f - trialProbability;
            int jumps = playerController != null ? playerController.totalJumpCount : 0;
            int depleted = playerController != null ? playerController.staminaDepletedCount : 0;
            debugText.text = $"[Phase:{currentPhase} / ID:{participantId}]\n" +
                             $"[Pattern:{counterbalancePattern} / {playOrder}番目 / {experimentMode}]\n" +
                             $"試練確率: {trialProbability * 100:F1}% / 救済: {reliefProb * 100:F1}%\n" +
                             $"生存時間: {currentSurvivalTime:F1}秒\n" +
                             $"ジャンプ: {jumps}回 / 息切れ: {depleted}回 / ミス: {totalMissCount}回\n";
        }
    }

    private IEnumerator WaitAndResetForGoal()
    {
        yield return new WaitForSeconds(3.0f);
        goalWaitCoroutine = null;
        if (currentPhase != SessionPhase.Playing) yield break;

        if (goalText != null) goalText.gameObject.SetActive(false);
        ResetTerrain(startImmediately: true);
    }
}