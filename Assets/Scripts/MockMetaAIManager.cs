using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Networking;
using TMPro;
using System.Text;

public class MockMetaAIManager : MonoBehaviour
{
    // 評価実験用のモード定義
    public enum ExperimentMode
    {
        MultiAgentAI,    // 提案手法：マルチエージェントDDA（記憶・計画・行動）
        SimpleRuleDDA,   // 比較手法1：単純ルールベースDDA（クリア+10% / ミス-10%）
        FixedDifficulty  // 比較手法2：難易度固定（50%固定）
    }

    [System.Serializable]
    public class LogData
    {
        public string experimentMode;      // 実験モード名
        public float survivalTime;         // 生存時間（またはクリア時間）
        public int missCount;              // 累計ミス回数
        public float currentProbability;   // プレイ時の試練確率
        public float presetNextProbability;// 比較モード時にUnity側で算出した次周回確率
        public int jumpCount;              // 累計ジャンプ回数
        public float leftInputTime;        // 左キー入力時間
        public float rightInputTime;       // 右キー入力時間
        public int reachedPieceCount;      // 到達したピース数
        public string deathPieceType;      // 敗因地形
        public bool isCleared;             // クリア成否
        public int staminaDepletedCount;   // スタミナ切れ回数
        public float totalDashTime;        // ダッシュ合計時間
    }

    [System.Serializable]
    public class ResponseData
    {
        public float newProbability;
        public string message;
    }

    [Header("実験モード設定")]
    public ExperimentMode experimentMode = ExperimentMode.MultiAgentAI;
    public float fixedProbability = 0.5f;   // FixedDifficulty時の固定確率
    public float ruleStepDelta = 0.10f;     // SimpleRuleDDA時の増減幅（±10%）
    public bool showGmTextInBaseline = false; // 比較モード時に定型メッセージを表示するか

    [Header("通信設定")]
    public string serverUrl = "http://127.0.0.1:5000/api/evaluate";

    [Header("プレイヤー公開用UI設定")]
    public TextMeshProUGUI clearProgressText; // クリア数表示（例: 0 / 10）
    public TextMeshProUGUI playTimeText;      // ステージごとのプレイタイム（0:00）
    public TextMeshProUGUI gmText;            // GMのセリフ表示
    public TextMeshProUGUI goalText;          // ゴール・全クリア時のメッセージ表示

    [Header("デバッグ用UI設定")]
    public TextMeshProUGUI debugText;
    public bool showDebugUI = true;           // 被験者実験時はfalseにする（Hキーでも切替可）

    [Header("実験・クリア条件の設定")]
    public int targetClearCount = 10;

    [Header("地形ピース（Prefab）の登録")]
    public GameObject startPrefab;
    public GameObject[] reliefPieces;
    public GameObject[] trialPieces;
    public GameObject goalPrefab;

    [Header("プレイヤー連動生成の設定")]
    public Transform player;
    public float pieceWidth = 5.0f;
    public float spawnDistance = 15.0f;
    public float spawnY = -3.0f;

    private float nextSpawnX = 0f;

    [Header("ゴールの設定")]
    public int piecesToGoal = 20;

    private int currentPieceCount = 0;
    private bool isGoalSpawned = false;

    private Vector3 playerStartPos;
    private PlayerController playerController;
    private List<GameObject> spawnedPieces = new List<GameObject>();
    private List<(float xPos, string type)> pieceHistory = new List<(float, string)>();

    // --- 内部パラメータ ---
    private float trialProbability = 0.5f;
    private float currentSurvivalTime = 0f;
    private int totalMissCount = 0;
    private int currentClearCount = 0;
    private int consecutiveHoleCount = 0;
    private bool isPlaying = false;
    private bool isThinking = false;
    private bool isGameCompleted = false;

    // --- 行動分析用ログ変数 ---
    private float currentLeftTime = 0f;
    private float currentRightTime = 0f;

    void Start()
    {
        trialProbability = (experimentMode == ExperimentMode.FixedDifficulty) ? fixedProbability : 0.5f;

        if (debugText != null) debugText.gameObject.SetActive(showDebugUI);
        if (gmText != null && experimentMode != ExperimentMode.MultiAgentAI && !showGmTextInBaseline)
        {
            gmText.text = "";
        }

        UpdatePublicClearUI();
        UpdatePlayTimeUI();
        UpdateDebugDisplay();

        if (player != null)
        {
            playerStartPos = player.position;
            playerController = player.GetComponent<PlayerController>();
        }
        ResetTerrain();
    }

    void Update()
    {
        // Hキーでデバッグ表示のON/OFFを切り替え（実験本番前の切り替え用）
        if (Input.GetKeyDown(KeyCode.H))
        {
            showDebugUI = !showDebugUI;
            if (debugText != null) debugText.gameObject.SetActive(showDebugUI);
        }

        // 全クリア後に「P」キーを押すと、UnityとPythonの両方を初期状態へリセット
        if (isGameCompleted)
        {
            if (Input.GetKeyDown(KeyCode.P))
            {
                RestartFullExperiment();
            }
            return;
        }

        if (isPlaying)
        {
            currentSurvivalTime += Time.deltaTime;
            RecordPlayerInputs();
            UpdatePlayTimeUI();
            UpdateDebugDisplay();
        }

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

        if (isPlaying && player != null && (player.position.x + spawnDistance) > nextSpawnX)
        {
            SpawnNextPiece();
        }
    }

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

    // 比較モード用：次周回の確率をUnity側で計算する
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

    public void OnPlayerDeath()
    {
        if (isGameCompleted || !isPlaying) return;

        isPlaying = false;
        totalMissCount++;

        var locInfo = AnalyzePlayerLocation();
        int jumps = playerController != null ? playerController.totalJumpCount : 0;
        int depleted = playerController != null ? playerController.staminaDepletedCount : 0;
        float dashTime = playerController != null ? playerController.totalDashTime : 0f;

        float prevProb = trialProbability;
        float presetNextProb = CalculateBaselineNextProbability(false);

        // 比較モード時は通信待ちをせず即座に確率と定型文を反映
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

        ResetTerrain();
    }

    public void OnPlayerGoal()
    {
        if (isGameCompleted || !isPlaying) return;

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
            isGameCompleted = true;
            if (goalText != null)
            {
                goalText.text = "GAME CLEAR!\nCongratulations!\n";
                goalText.gameObject.SetActive(true);
            }
            UpdateDebugDisplay();
            return;
        }

        if (goalText != null)
        {
            goalText.text = $"STAGE CLEAR! ({currentClearCount}/{targetClearCount})";
            goalText.gameObject.SetActive(true);
        }
        StartCoroutine(WaitAndResetForGoal());
    }

    private IEnumerator SendLogToServer(float survivalTime, int missCount, float currentProb, float presetNextProb, int jumps, float leftTime, float rightTime, int reached, string pieceType, bool cleared, int depleted, float dashTime)
    {
        isThinking = true;

        LogData log = new LogData
        {
            experimentMode = experimentMode.ToString(),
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
            else if (experimentMode == ExperimentMode.MultiAgentAI)
            {
                // MultiAgentAIモードの時のみ、AIの決定した確率とセリフを反映
                string responseText = request.downloadHandler.text;
                ResponseData response = JsonUtility.FromJson<ResponseData>(responseText);

                trialProbability = response.newProbability;
                if (gmText != null) gmText.text = response.message;
                UpdateDebugDisplay();
            }
        }

        isThinking = false;
    }

    // Python側の記憶（Memory）をリセットする通信
    private IEnumerator SendResetMemoryToServer()
    {
        string resetUrl = serverUrl.Replace("/api/evaluate", "/api/reset_memory");
        using (UnityWebRequest request = new UnityWebRequest(resetUrl, "POST"))
        {
            request.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes("{}"));
            request.downloadHandler = new DownloadHandlerBuffer();
            request.SetRequestHeader("Content-Type", "application/json");

            yield return request.SendWebRequest();

            if (request.result == UnityWebRequest.Result.Success)
            {
                Debug.Log("【システム通知】Pythonサーバー側の記憶（Memory）もリセットしました。");
            }
            else
            {
                Debug.LogWarning("Python側の記憶リセット通信に失敗しました: " + request.error);
            }
        }
    }

    private void ResetTerrain()
    {
        isPlaying = false;

        foreach (GameObject piece in spawnedPieces)
        {
            if (piece != null) Destroy(piece);
        }
        spawnedPieces.Clear();
        pieceHistory.Clear();

        if (player != null)
        {
            player.position = playerStartPos;
            Rigidbody2D rb = player.GetComponent<Rigidbody2D>();
            if (rb != null) rb.velocity = Vector2.zero;

            if (playerController != null)
            {
                playerController.RespawnReset();
            }
        }

        nextSpawnX = playerStartPos.x;
        currentPieceCount = 0;
        consecutiveHoleCount = 0;
        isGoalSpawned = false;

        if (startPrefab != null)
        {
            GameObject startPiece = Instantiate(startPrefab, new Vector3(nextSpawnX, spawnY, 0f), Quaternion.identity);
            spawnedPieces.Add(startPiece);
            pieceHistory.Add((nextSpawnX, "Start"));
            nextSpawnX += pieceWidth;
        }

        for (int i = 0; i < 3; i++)
        {
            SpawnNextPiece(forceSafe: true);
        }

        currentSurvivalTime = 0f;
        currentLeftTime = 0f;
        currentRightTime = 0f;
        UpdatePlayTimeUI();
        isPlaying = true;
    }

    // 10回達成後の実験リセット（Pキー用：Unity・Python双方をリセット）
    public void RestartFullExperiment()
    {
        currentClearCount = 0;
        totalMissCount = 0;
        trialProbability = (experimentMode == ExperimentMode.FixedDifficulty) ? fixedProbability : 0.5f;
        isGameCompleted = false;

        if (goalText != null) goalText.gameObject.SetActive(false);
        if (gmText != null) gmText.text = "";

        UpdatePublicClearUI();
        ResetTerrain();
        UpdateDebugDisplay();

        // Python側の短期記憶と試行カウンターもリセット
        StartCoroutine(SendResetMemoryToServer());
    }

    private bool IsHolePiece(GameObject prefab)
    {
        if (prefab == null) return false;
        string lowerName = prefab.name.ToLower();
        return lowerName.Contains("piece_hole");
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
                        if (!IsHolePiece(p))
                        {
                            nonHoleTrials.Add(p);
                        }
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

                if (IsHolePiece(pieceToSpawn))
                {
                    consecutiveHoleCount++;
                }
                else
                {
                    consecutiveHoleCount = 0;
                }
            }
            currentPieceCount++;
        }

        if (pieceToSpawn != null)
        {
            Vector3 spawnPos = new Vector3(nextSpawnX, spawnY, 0f);
            GameObject newPiece = Instantiate(pieceToSpawn, spawnPos, Quaternion.identity);
            spawnedPieces.Add(newPiece);
            pieceHistory.Add((nextSpawnX, spawnedType));
            nextSpawnX += pieceWidth;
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
            debugText.text = $"[モード: {experimentMode}]\n" +
                             $"試練確率: {trialProbability * 100:F1}%\n" +
                             $"救済確率: {reliefProb * 100:F1}%\n" +
                             $"生存時間: {currentSurvivalTime:F1}秒\n" +
                             $"ジャンプ: {jumps}回\n" +
                             $"息切れ: {depleted}回\n" +
                             $"ミス: {totalMissCount}回\n";
        }
    }

    private IEnumerator WaitAndResetForGoal()
    {
        yield return new WaitForSeconds(3.0f);
        if (!isGameCompleted && goalText != null)
        {
            goalText.gameObject.SetActive(false);
        }
        if (!isGameCompleted)
        {
            ResetTerrain();
        }
    }
}