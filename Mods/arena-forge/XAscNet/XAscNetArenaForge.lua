-- Arena Forge: native PGR-styled custom multi-wave & dual-boss encounter composer with share codes.
-- Built on the client's Settings screen (UiSet.prefab) and component prefabs so it matches PGR's native UI styling
-- across editions. Communicates with AscNet.GameServer via /arenaforge chat commands and opens UiBattleRoleRoom directly.
local I18n = require("XAscNet/XAscNetI18n")
local U = CS.UnityEngine
local UI = U.UI
local Forge = {}
local isAndroid = U.Application.platform == U.RuntimePlatform.Android

local UI_NAME = "UiArenaForge"
local PREFAB_SET = "Assets/Product/Ui/Prefab/UiSet.prefab"
local PREFAB_OTHER = "Assets/Product/Ui/ComponentPrefab/Set/PanelOtherPC.prefab"
local PREFAB_NUMBER = "Assets/Product/Ui/Prefab/UiSetNumber.prefab"
local OTHER_ROWS = "SView /Viewport/PanelContent/"

local STAGE_MIN = 30162552
local STAGE_MAX = 30162562
local BUFF_MAX = 6
local MAX_WAVES = 3
local MAX_WAVE_ENEMIES = 8
local MAX_LEVEL = 2000
local MAX_HP = 500000000
local DEFAULT_HP = 5000000
local SEARCH_LIMIT = 8
local LOG_LINES = 3
local FEEDBACK_SENDER = 88001 -- ChatModule.BuildCommandFeedback
local TIMEOUT_SECONDS = 8

local COLOR_FIGHT = U.Color(0.75, 0.14, 0.18, 1)
local COLOR_PRIMARY = U.Color(0.14, 0.34, 0.62, 1)
local COLOR_ACCENT = U.Color(0.42, 0.22, 0.62, 1)
local COLOR_DARK = U.Color(0.18, 0.18, 0.20, 1)
local COLOR_MUTED = U.Color(0.32, 0.32, 0.35, 1)
local COLOR_DANGER = U.Color(0.58, 0.14, 0.14, 1)

-- The 6 base Reform Balance stages (30162552..30162557) each load a distinct 3D arena terrain.
local ARENAS = {
    {id = 30162552, name = "Arena I",   scene = "Scene05202a"},
    {id = 30162553, name = "Arena II",  scene = "Scene05302"},
    {id = 30162554, name = "Arena III", scene = "Scene05802b"},
    {id = 30162555, name = "Arena IV",  scene = "Scene06102c"},
    {id = 30162556, name = "Arena V",   scene = "Scene06302a"},
    {id = 30162557, name = "Arena VI",  scene = "Scene06602s"},
}

local TEXT = {
    title = {en = "Arena Forge", ja = "アリーナフォージ", ko = "아레나 포지", ["zh-CN"] = "竞技场工坊", ["zh-TW"] = "競技場工坊"},
    tab_quick = {en = "Quick Play", ja = "クイックプレイ", ko = "빠른 플레이", ["zh-CN"] = "快速开始", ["zh-TW"] = "快速開始"},
    tab_build = {en = "Build Fight", ja = "バトル作成", ko = "전투 구성", ["zh-CN"] = "自定义战斗", ["zh-TW"] = "自訂戰鬥"},
    tab_adv = {en = "Advanced", ja = "詳細設定", ko = "고급 설정", ["zh-CN"] = "高级设置", ["zh-TW"] = "進階設定"},
    rand_title = {en = "Randomizer Mode", ja = "ランダム生成モード", ko = "무작위 모드", ["zh-CN"] = "随机模式", ["zh-TW"] = "隨機模式"},
    rand_sub = {
        en = "Roll a randomized encounter with random arena, waves, and enemies.",
        ja = "ランダムなアリーナ・ウェーブ・敵編成を生成します。",
        ko = "무작위 아레나, 웨이브, 적 구성을 생성합니다.",
        ["zh-CN"] = "随机生成场地、波次和敌人配置。",
        ["zh-TW"] = "隨機生成場地、波次與敵人配置。",
    },
    roll = {en = "Roll", ja = "生成", ko = "생성", ["zh-CN"] = "随机", ["zh-TW"] = "隨機"},
    roll_fight = {en = "Roll & FIGHT", ja = "生成して出撃", ko = "생성 후 출격", ["zh-CN"] = "随机并出击", ["zh-TW"] = "隨機並出擊"},
    rolled_msg = {
        en = "Rolled %s — inspect in Build Fight or click FIGHT.",
        ja = "%s を生成しました — 「バトル作成」で確認するか「出撃」を押してください。",
        ko = "%s 생성됨 — 전투 구성에서 확인하거나 출격하세요.",
        ["zh-CN"] = "已生成 %s — 可在自定义战斗查看或点击出击。",
        ["zh-TW"] = "已生成 %s — 可在自訂戰鬥查看或點擊出擊。",
    },
    rush_title = {en = "Featured Boss Rushes", ja = "おすすめボスラッシュ", ko = "추천 보스 러시", ["zh-CN"] = "精选 Boss 连战", ["zh-TW"] = "精選 Boss 連戰"},
    rush_sub = {
        en = "Pick a fight and jump straight into Battle Role Room in one click.",
        ja = "プリセットを選んでワンタップで出撃準備画面へ進みます。",
        ko = "프리셋을 선택해 한 번에 출격 준비 화면으로 이동합니다.",
        ["zh-CN"] = "选择预设配置，一键进入编队出击界面。",
        ["zh-TW"] = "選擇預設配置，一鍵進入編隊出擊介面。",
    },
    rush_empty = {
        en = "Boss catalog is empty; try Build Fight or paste a share code below.",
        ja = "ボスカタログが空です。「バトル作成」または下の共有コードをお試しください。",
        ko = "보스 카탈로그가 비어 있습니다. 전투 구성 또는 공유 코드를 이용하세요.",
        ["zh-CN"] = "Boss 目录为空，请尝试自定义战斗或粘贴下方的分享码。",
        ["zh-TW"] = "Boss 目錄為空，請嘗試自訂戰鬥或貼上下方的分享碼。",
    },
    fight = {en = "FIGHT", ja = "出撃", ko = "출격", ["zh-CN"] = "出击", ["zh-TW"] = "出擊"},
    friend_title = {en = "Play a Friend's Code", ja = "共有コードで遊ぶ", ko = "공유 코드로 플레이", ["zh-CN"] = "使用分享码出击", ["zh-TW"] = "使用分享碼出擊"},
    friend_sub = {
        en = "Paste an AF1:... share code from Discord or a friend and launch in one click.",
        ja = "AF1:... 形式の共有コードを貼り付けてワンタップで開始します。",
        ko = "AF1:... 공유 코드를 붙여넣어 바로 시작하세요.",
        ["zh-CN"] = "粘贴 AF1:... 分享码即可一键开始战斗。",
        ["zh-TW"] = "貼上 AF1:... 分享碼即可一鍵開始戰鬥。",
    },
    paste = {en = "Paste", ja = "貼付", ko = "붙여넣기", ["zh-CN"] = "粘贴", ["zh-TW"] = "貼上"},
    clip_empty = {en = "Clipboard is empty.", ja = "クリップボードが空です。", ko = "클립보드가 비어 있습니다.", ["zh-CN"] = "剪贴板为空。", ["zh-TW"] = "剪貼簿為空。"},
    pasted = {en = "Pasted share code.", ja = "共有コードを貼り付けました。", ko = "공유 코드를 붙여넣었습니다.", ["zh-CN"] = "已粘贴分享码。", ["zh-TW"] = "已貼上分享碼。"},
    noreply = {en = "No server replies yet.", ja = "サーバーからの応答はまだありません。", ko = "서버 응답이 아직 없습니다.", ["zh-CN"] = "暂无服务器回复。", ["zh-TW"] = "暫無伺服器回覆。"},
    rand_balanced = {en = "Balanced", ja = "バランス", ko = "밸런스", ["zh-CN"] = "均衡", ["zh-TW"] = "均衡"},
    rand_balanced_desc = {
        en = "2 waves · mixed elites + bosses · random arena",
        ja = "2ウェーブ · 精鋭+ボス混成 · ランダムアリーナ",
        ko = "2웨이브 · 정예+보스 혼합 · 무작위 아레나",
        ["zh-CN"] = "2波 · 精英与Boss混合 · 随机场地",
        ["zh-TW"] = "2波 · 菁英與Boss混合 · 隨機場地",
    },
    rand_boss_rush = {en = "Boss Rush", ja = "ボスラッシュ", ko = "보스 러시", ["zh-CN"] = "Boss 连战", ["zh-TW"] = "Boss 連戰"},
    rand_boss_rush_desc = {
        en = "3 waves · 1-2 bosses per wave · random arena",
        ja = "3ウェーブ · 各ウェーブ1〜2体ボス · ランダムアリーナ",
        ko = "3웨이브 · 웨이브당 보스 1~2기 · 무작위 아레나",
        ["zh-CN"] = "3波 · 每波1-2个Boss · 随机场地",
        ["zh-TW"] = "3波 · 每波1-2個Boss · 隨機場地",
    },
    rand_swarm = {en = "Swarm", ja = "大群戦", ko = "물량전", ["zh-CN"] = "群战", ["zh-TW"] = "群戰"},
    rand_swarm_desc = {
        en = "2-3 waves · 4-6 enemies per wave · random arena",
        ja = "2〜3ウェーブ · 各ウェーブ4〜6体 · ランダムアリーナ",
        ko = "2~3웨이브 · 웨이브당 4~6기 · 무작위 아레나",
        ["zh-CN"] = "2-3波 · 每波4-6个敌人 · 随机场地",
        ["zh-TW"] = "2-3波 · 每波4-6個敵人 · 隨機場地",
    },
    rand_chaos = {en = "Chaos", ja = "カオス", ko = "카오스", ["zh-CN"] = "混沌", ["zh-TW"] = "混沌"},
    rand_chaos_desc = {
        en = "1-3 waves · random bosses, difficulty, arena & BGM",
        ja = "1〜3ウェーブ · ボス・難易度・アリーナ・BGMすべてランダム",
        ko = "1~3웨이브 · 보스·난이도·아레나·BGM 무작위",
        ["zh-CN"] = "1-3波 · 随机Boss、难度、场地与BGM",
        ["zh-TW"] = "1-3波 · 隨機Boss、難度、場地與BGM",
    },
    diff_1 = {en = "Normal", ja = "ノーマル", ko = "보통", ["zh-CN"] = "普通", ["zh-TW"] = "普通"},
    diff_2 = {en = "Hard", ja = "ハード", ko = "어려움", ["zh-CN"] = "困难", ["zh-TW"] = "困難"},
    diff_3 = {en = "Nightmare", ja = "ナイトメア", ko = "악몽", ["zh-CN"] = "噩梦", ["zh-TW"] = "惡夢"},
    diff_4 = {en = "Hell", ja = "ヘル", ko = "지옥", ["zh-CN"] = "地狱", ["zh-TW"] = "地獄"},
    bgm_preview = {en = "Previewing BGM: %s", ja = "BGMを試聴中: %s", ko = "BGM 미리듣기: %s", ["zh-CN"] = "正在试听 BGM:%s", ["zh-TW"] = "正在試聽 BGM:%s"},
    audio_unavail = {en = "Audio preview unavailable.", ja = "試聴できません。", ko = "미리듣기를 사용할 수 없습니다.", ["zh-CN"] = "无法试听。", ["zh-TW"] = "無法試聽。"},
    bgm_label_random = {en = "Random Track (rolled on launch)", ja = "ランダム曲(出撃時に決定)", ko = "무작위 곡(출격 시 결정)", ["zh-CN"] = "随机曲目(出击时抽取)", ["zh-TW"] = "隨機曲目(出擊時抽取)"},
    bgm_custom = {en = "Custom", ja = "カスタム", ko = "사용자 지정", ["zh-CN"] = "自定义", ["zh-TW"] = "自訂"},
    bgm_default = {en = "Stage Default", ja = "ステージ標準", ko = "스테이지 기본", ["zh-CN"] = "关卡默认", ["zh-TW"] = "關卡預設"},
    err_chat = {en = "Chat service is not ready (log in first).", ja = "チャットサービスの準備ができていません(先にログインしてください)。", ko = "채팅 서비스가 준비되지 않았습니다(먼저 로그인하세요).", ["zh-CN"] = "聊天服务未就绪(请先登录)。", ["zh-TW"] = "聊天服務尚未就緒(請先登入)。"},
    sending = {en = "Sending /%s", ja = "送信中 /%s", ko = "전송 중 /%s", ["zh-CN"] = "正在发送 /%s", ["zh-TW"] = "正在傳送 /%s"},
    err_timeout = {en = "Timed out waiting for server reply.", ja = "サーバーの応答待ちがタイムアウトしました。", ko = "서버 응답 대기 시간이 초과되었습니다.", ["zh-CN"] = "等待服务器回复超时。", ["zh-TW"] = "等待伺服器回覆逾時。"},
    boss_tag = {en = "BOSS", ja = "ボス", ko = "보스", ["zh-CN"] = "Boss", ["zh-TW"] = "Boss"},
    err_wave_exceeds = {en = "Wave %d exceeds %d enemies.", ja = "ウェーブ%dが敵%d体の上限を超えています。", ko = "웨이브 %d이(가) 적 %d기를 초과했습니다.", ["zh-CN"] = "第 %d 波超过 %d 个敌人的上限。", ["zh-TW"] = "第 %d 波超過 %d 個敵人的上限。"},
    err_add_boss = {en = "Add at least one boss to a wave first.", ja = "先にウェーブへボスを1体以上追加してください。", ko = "먼저 웨이브에 보스를 1기 이상 추가하세요.", ["zh-CN"] = "请先向波次中添加至少一个 Boss。", ["zh-TW"] = "請先向波次中加入至少一個 Boss。"},
    err_format = {en = "Invalid format. Expected AF1:<stageId>:a<0-6>:h<0-6>:w1=...", ja = "形式が正しくありません。AF1:<stageId>:a<0-6>:h<0-6>:w1=... の形式で入力してください。", ko = "형식이 올바르지 않습니다. AF1:<stageId>:a<0-6>:h<0-6>:w1=... 형식이어야 합니다.", ["zh-CN"] = "格式无效。应为 AF1:<stageId>:a<0-6>:h<0-6>:w1=...", ["zh-TW"] = "格式無效。應為 AF1:<stageId>:a<0-6>:h<0-6>:w1=..."},
    err_stage_range = {en = "StageId must be between %d and %d.", ja = "StageIdは%d〜%dの範囲で指定してください。", ko = "StageId는 %d~%d 범위여야 합니다.", ["zh-CN"] = "StageId 必须在 %d 到 %d 之间。", ["zh-TW"] = "StageId 必須介於 %d 到 %d 之間。"},
    err_buff_range = {en = "ATK and HP buffs must be between 0 and 6.", ja = "ATKとHPのバフは0〜6で指定してください。", ko = "ATK와 HP 버프는 0~6 사이여야 합니다.", ["zh-CN"] = "ATK 与 HP 增益必须在 0 到 6 之间。", ["zh-TW"] = "ATK 與 HP 增益必須介於 0 到 6 之間。"},
    err_segment = {en = "Invalid wave segment: %s", ja = "ウェーブの指定が正しくありません: %s", ko = "웨이브 구간이 올바르지 않습니다: %s", ["zh-CN"] = "波次片段无效:%s", ["zh-TW"] = "波次片段無效:%s"},
    err_dup_wave = {en = "Duplicate wave w%s", ja = "ウェーブw%sが重複しています", ko = "웨이브 w%s이(가) 중복되었습니다", ["zh-CN"] = "波次 w%s 重复", ["zh-TW"] = "波次 w%s 重複"},
    err_empty_entry = {en = "Empty enemy entry in w%s", ja = "w%sに空の敵指定があります", ko = "w%s에 비어 있는 적 항목이 있습니다", ["zh-CN"] = "w%s 中存在空的敌人条目", ["zh-TW"] = "w%s 中存在空的敵人項目"},
    err_enemy_entry = {en = "Invalid enemy entry: %s", ja = "敵の指定が正しくありません: %s", ko = "적 항목이 올바르지 않습니다: %s", ["zh-CN"] = "敌人条目无效:%s", ["zh-TW"] = "敵人項目無效:%s"},
    err_npc = {en = "NpcId must be > 0.", ja = "NpcIdは1以上にしてください。", ko = "NpcId는 0보다 커야 합니다.", ["zh-CN"] = "NpcId 必须大于 0。", ["zh-TW"] = "NpcId 必須大於 0。"},
    err_level_range = {en = "Level must be 1..%s", ja = "レベルは1〜%sで指定してください。", ko = "레벨은 1~%s 범위여야 합니다.", ["zh-CN"] = "等级必须在 1 到 %s 之间。", ["zh-TW"] = "等級必須介於 1 到 %s 之間。"},
    err_hp_range = {en = "HP must be 1..%s", ja = "HPは1〜%sで指定してください。", ko = "HP는 1~%s 범위여야 합니다.", ["zh-CN"] = "HP 必须在 1 到 %s 之间。", ["zh-TW"] = "HP 必須介於 1 到 %s 之間。"},
    err_count_range = {en = "Count must be 1..%s", ja = "数は1〜%sで指定してください。", ko = "수량은 1~%s 범위여야 합니다.", ["zh-CN"] = "数量必须在 1 到 %s 之间。", ["zh-TW"] = "數量必須介於 1 到 %s 之間。"},
    err_wave_total = {en = "Wave %d exceeds %d total enemies.", ja = "ウェーブ%dの敵が合計%d体を超えています。", ko = "웨이브 %d의 적이 총 %d기를 초과했습니다.", ["zh-CN"] = "第 %d 波敌人总数超过 %d 个。", ["zh-TW"] = "第 %d 波敵人總數超過 %d 個。"},
    err_wave_count = {en = "Share code must contain 1 to 3 non-empty waves.", ja = "共有コードには1〜3個の空でないウェーブが必要です。", ko = "공유 코드에는 비어 있지 않은 웨이브가 1~3개 있어야 합니다.", ["zh-CN"] = "分享码必须包含 1 到 3 个非空波次。", ["zh-TW"] = "分享碼必須包含 1 到 3 個非空波次。"},
    catalog_empty = {en = "Enemy catalog is empty.", ja = "敵カタログが空です。", ko = "적 카탈로그가 비어 있습니다.", ["zh-CN"] = "敌人目录为空。", ["zh-TW"] = "敵人目錄為空。"},
    random_summary = {en = "%s · %s · %d wave(s) / %d enemies (%s)", ja = "%s · %s · %dウェーブ / 敵%d体 (%s)", ko = "%s · %s · %d웨이브 / 적 %d기 (%s)", ["zh-CN"] = "%s · %s · %d 波 / %d 个敌人 (%s)", ["zh-TW"] = "%s · %s · %d 波 / %d 個敵人 (%s)"},
    preset_dual = {en = "Dual Boss Clash", ja = "デュアルボス激突", ko = "듀얼 보스 격돌", ["zh-CN"] = "双 Boss 对决", ["zh-TW"] = "雙 Boss 對決"},
    preset_gauntlet = {en = "3-Wave Boss Gauntlet", ja = "3ウェーブ ボスガントレット", ko = "3웨이브 보스 건틀릿", ["zh-CN"] = "三波 Boss 连战", ["zh-TW"] = "三波 Boss 連戰"},
    preset_triple = {en = "Triple Threat", ja = "トリプルスレット", ko = "트리플 위협", ["zh-CN"] = "三重威胁", ["zh-TW"] = "三重威脅"},
    preset_nightmare = {en = "Nightmare Rush", ja = "ナイトメアラッシュ", ko = "악몽 러시", ["zh-CN"] = "噩梦冲锋", ["zh-TW"] = "惡夢衝鋒"},
    preset_hellfire = {en = "Hellfire Swarm", ja = "ヘルファイア大群", ko = "지옥불 군단", ["zh-CN"] = "地狱火群战", ["zh-TW"] = "地獄火群戰"},
    wave_label_1 = {en = "1 Wave", ja = "1ウェーブ", ko = "1웨이브", ["zh-CN"] = "1波", ["zh-TW"] = "1波"},
    wave_label_3 = {en = "3 Waves", ja = "3ウェーブ", ko = "3웨이브", ["zh-CN"] = "3波", ["zh-TW"] = "3波"},
    desc_triple = {en = "%s + %s + %s (all at once!)", ja = "%s + %s + %s(同時出現!)", ko = "%s + %s + %s (동시 등장!)", ["zh-CN"] = "%s + %s + %s(同时出现!)", ["zh-TW"] = "%s + %s + %s(同時出現!)"},
    diff_desc_1 = {en = "Lv.80 · 1.0x HP · No Buffs", ja = "Lv.80 · HP 1.0倍 · バフなし", ko = "Lv.80 · HP 1.0배 · 버프 없음", ["zh-CN"] = "Lv.80 · HP 1.0倍 · 无增益", ["zh-TW"] = "Lv.80 · HP 1.0倍 · 無增益"},
    diff_desc_2 = {en = "Lv.100 · 1.5x HP · Buffs +2", ja = "Lv.100 · HP 1.5倍 · バフ +2", ko = "Lv.100 · HP 1.5배 · 버프 +2", ["zh-CN"] = "Lv.100 · HP 1.5倍 · 增益 +2", ["zh-TW"] = "Lv.100 · HP 1.5倍 · 增益 +2"},
    diff_desc_3 = {en = "Lv.130 · 2.5x HP · Buffs +4", ja = "Lv.130 · HP 2.5倍 · バフ +4", ko = "Lv.130 · HP 2.5배 · 버프 +4", ["zh-CN"] = "Lv.130 · HP 2.5倍 · 增益 +4", ["zh-TW"] = "Lv.130 · HP 2.5倍 · 增益 +4"},
    diff_desc_4 = {en = "Lv.160 · 4.0x HP · Buffs +6", ja = "Lv.160 · HP 4.0倍 · バフ +6", ko = "Lv.160 · HP 4.0배 · 버프 +6", ["zh-CN"] = "Lv.160 · HP 4.0倍 · 增益 +6", ["zh-TW"] = "Lv.160 · HP 4.0倍 · 增益 +6"},
    arena_name = {en = "Arena %s", ja = "アリーナ%s", ko = "아레나 %s", ["zh-CN"] = "竞技场 %s", ["zh-TW"] = "競技場 %s"},
    card_diff = {en = "Difficulty", ja = "難易度", ko = "난이도", ["zh-CN"] = "难度", ["zh-TW"] = "難度"},
    diff_toast = {en = "Difficulty: %s (%s)", ja = "難易度: %s (%s)", ko = "난이도: %s (%s)", ["zh-CN"] = "难度:%s(%s)", ["zh-TW"] = "難度:%s(%s)"},
    card_env = {en = "Arena & Music", ja = "アリーナ&BGM", ko = "아레나 & BGM", ["zh-CN"] = "场地与 BGM", ["zh-TW"] = "場地與 BGM"},
    env_sub = {en = "Arena: %s (%s)  ·  BGM: %s", ja = "アリーナ: %s (%s)  ·  BGM: %s", ko = "아레나: %s (%s)  ·  BGM: %s", ["zh-CN"] = "场地:%s(%s)  ·  BGM:%s", ["zh-TW"] = "場地:%s(%s)  ·  BGM:%s"},
    arena_toast = {en = "Arena: %s (%s)", ja = "アリーナ: %s (%s)", ko = "아레나: %s (%s)", ["zh-CN"] = "场地:%s(%s)", ["zh-TW"] = "場地:%s(%s)"},
    bgm_btn_random = {en = "Random BGM", ja = "ランダムBGM", ko = "무작위 BGM", ["zh-CN"] = "随机 BGM", ["zh-TW"] = "隨機 BGM"},
    bgm_toast_default = {en = "BGM: Stage Default", ja = "BGM: ステージ標準", ko = "BGM: 스테이지 기본", ["zh-CN"] = "BGM:关卡默认", ["zh-TW"] = "BGM:關卡預設"},
    bgm_toast_random = {en = "BGM: Random Track on launch", ja = "BGM: 出撃時にランダム選曲", ko = "BGM: 출격 시 무작위 곡", ["zh-CN"] = "BGM:出击时随机曲目", ["zh-TW"] = "BGM:出擊時隨機曲目"},
    bgm_none = {en = "No matching BGM tracks found.", ja = "該当するBGMがありません。", ko = "일치하는 BGM 트랙이 없습니다.", ["zh-CN"] = "未找到匹配的 BGM。", ["zh-TW"] = "找不到符合的 BGM。"},
    preview = {en = "Preview", ja = "試聴", ko = "미리듣기", ["zh-CN"] = "试听", ["zh-TW"] = "試聽"},
    selected = {en = "Selected", ja = "選択中", ko = "선택됨", ["zh-CN"] = "已选择", ["zh-TW"] = "已選擇"},
    select = {en = "Select", ja = "選択", ko = "선택", ["zh-CN"] = "选择", ["zh-TW"] = "選擇"},
    bgm_selected = {en = "BGM selected: %s", ja = "BGMを選択しました: %s", ko = "BGM 선택됨: %s", ["zh-CN"] = "已选择 BGM:%s", ["zh-TW"] = "已選擇 BGM:%s"},
    bgm_search_ph = {en = "Search BGM track (e.g. Narwhal, Lamia, Hikari)...", ja = "BGM曲を検索(例: Narwhal, Lamia, Hikari)...", ko = "BGM 트랙 검색 (예: Narwhal, Lamia, Hikari)...", ["zh-CN"] = "搜索 BGM(例如 Narwhal、Lamia、Hikari)...", ["zh-TW"] = "搜尋 BGM(例如 Narwhal、Lamia、Hikari)..."},
    card_enc = {en = "Your Encounter", ja = "編成中のバトル", ko = "내 전투", ["zh-CN"] = "当前战斗", ["zh-TW"] = "目前戰鬥"},
    enc_hint = {en = "Click a wave to select it, then pick bosses below.", ja = "ウェーブをタップして選択し、下からボスを選んでください。", ko = "웨이브를 눌러 선택한 뒤 아래에서 보스를 고르세요.", ["zh-CN"] = "点击波次选中,然后在下方挑选 Boss。", ["zh-TW"] = "點擊波次選取,再於下方挑選 Boss。"},
    enc_none = {en = "Wave %d selected — click a wave or pick bosses below.", ja = "ウェーブ%dを選択中 — ウェーブをタップするか、下からボスを選んでください。", ko = "웨이브 %d 선택됨 — 웨이브를 누르거나 아래에서 보스를 고르세요.", ["zh-CN"] = "已选中第 %d 波 — 点击波次或在下方挑选 Boss。", ["zh-TW"] = "已選取第 %d 波 — 點擊波次或於下方挑選 Boss。"},
    enc_ready = {en = "%d wave(s), %d boss(es) ready (%s) — Wave %d selected.", ja = "%dウェーブ・ボス%d体 準備完了 (%s) — ウェーブ%dを選択中。", ko = "%d웨이브, 보스 %d기 준비 완료 (%s) — 웨이브 %d 선택됨.", ["zh-CN"] = "%d 波、%d 个 Boss 已就绪(%s)— 已选中第 %d 波。", ["zh-TW"] = "%d 波、%d 個 Boss 已就緒(%s)— 已選取第 %d 波。"},
    wave_empty = {en = "%sWave %d:  <color=#666666>Empty — click to add bosses</color>", ja = "%sウェーブ%d:  <color=#666666>空 — タップしてボスを追加</color>", ko = "%s웨이브 %d:  <color=#666666>비어 있음 — 눌러서 보스 추가</color>", ["zh-CN"] = "%s第 %d 波:  <color=#666666>空 — 点击添加 Boss</color>", ["zh-TW"] = "%s第 %d 波:  <color=#666666>空 — 點擊加入 Boss</color>"},
    wave_filled = {en = "%sWave %d <color=#555555>(%d/%d)</color>:  %s", ja = "%sウェーブ%d <color=#555555>(%d/%d)</color>:  %s", ko = "%s웨이브 %d <color=#555555>(%d/%d)</color>:  %s", ["zh-CN"] = "%s第 %d 波 <color=#555555>(%d/%d)</color>:  %s", ["zh-TW"] = "%s第 %d 波 <color=#555555>(%d/%d)</color>:  %s"},
    clear = {en = "Clear", ja = "クリア", ko = "초기화", ["zh-CN"] = "清空", ["zh-TW"] = "清空"},
    cleared = {en = "Cleared encounter.", ja = "編成をクリアしました。", ko = "전투 구성을 초기화했습니다.", ["zh-CN"] = "已清空战斗。", ["zh-TW"] = "已清空戰鬥。"},
    copy_code = {en = "Copy Code", ja = "コードをコピー", ko = "코드 복사", ["zh-CN"] = "复制分享码", ["zh-TW"] = "複製分享碼"},
    copied_friends = {en = "Copied share code! Send it to friends.", ja = "共有コードをコピーしました!友達に送ってください。", ko = "공유 코드를 복사했습니다! 친구에게 보내세요.", ["zh-CN"] = "已复制分享码!发给朋友吧。", ["zh-TW"] = "已複製分享碼!傳給朋友吧。"},
    log_copied = {en = "Copied: %s", ja = "コピーしました: %s", ko = "복사됨: %s", ["zh-CN"] = "已复制:%s", ["zh-TW"] = "已複製:%s"},
    log_imported = {en = "Imported: %s", ja = "読み込みました: %s", ko = "가져옴: %s", ["zh-CN"] = "已导入:%s", ["zh-TW"] = "已匯入:%s"},
    desync_on = {en = "AI Desync: ON", ja = "AI非同期: ON", ko = "AI 비동기: ON", ["zh-CN"] = "AI 异步:开", ["zh-TW"] = "AI 非同步:開"},
    desync_off = {en = "AI Desync: OFF", ja = "AI非同期: OFF", ko = "AI 비동기: OFF", ["zh-CN"] = "AI 异步:关", ["zh-TW"] = "AI 非同步:關"},
    desync_on_toast = {en = "AI Desync ON: duplicate bosses move independently.", ja = "AI非同期ON: 重複したボスがそれぞれ独立して動きます。", ko = "AI 비동기 ON: 중복된 보스가 각각 독립적으로 움직입니다.", ["zh-CN"] = "AI 异步已开启:重复的 Boss 将独立行动。", ["zh-TW"] = "AI 非同步已開啟:重複的 Boss 將獨立行動。"},
    desync_off_toast = {en = "AI Desync OFF: synced spawns.", ja = "AI非同期OFF: 同期して出現します。", ko = "AI 비동기 OFF: 동기화되어 등장합니다.", ["zh-CN"] = "AI 异步已关闭:同步生成。", ["zh-TW"] = "AI 非同步已關閉:同步生成。"},
    card_add = {en = "Add Bosses", ja = "ボスを追加", ko = "보스 추가", ["zh-CN"] = "添加 Boss", ["zh-TW"] = "加入 Boss"},
    boss_loaded = {en = "%d bosses & elites loaded — click any boss to add to the selected wave.", ja = "ボス・精鋭%d体を読み込みました — ボスをタップすると選択中のウェーブに追加されます。", ko = "보스·정예 %d기를 불러왔습니다 — 보스를 누르면 선택한 웨이브에 추가됩니다.", ["zh-CN"] = "已载入 %d 个 Boss 与精英 — 点击 Boss 即可加入选中的波次。", ["zh-TW"] = "已載入 %d 個 Boss 與菁英 — 點擊 Boss 即可加入選取的波次。"},
    boss_none_loaded = {en = "No bosses loaded from client tables yet — reopen after login or enter NpcId in Advanced.", ja = "クライアントのテーブルからボスをまだ読み込めていません — ログイン後に開き直すか、詳細設定でNpcIdを入力してください。", ko = "클라이언트 테이블에서 보스를 아직 불러오지 못했습니다 — 로그인 후 다시 열거나 고급 설정에서 NpcId를 입력하세요.", ["zh-CN"] = "尚未从客户端表中载入 Boss — 请登录后重新打开,或在高级设置中输入 NpcId。", ["zh-TW"] = "尚未從客戶端表載入 Boss — 請登入後重新開啟,或於進階設定輸入 NpcId。"},
    wave_full = {en = "Wave %d is full (%d/%d).", ja = "ウェーブ%dは満員です (%d/%d)。", ko = "웨이브 %d이(가) 가득 찼습니다 (%d/%d).", ["zh-CN"] = "第 %d 波已满(%d/%d)。", ["zh-TW"] = "第 %d 波已滿(%d/%d)。"},
    added_wave = {en = "Added %s to Wave %d.", ja = "%sをウェーブ%dに追加しました。", ko = "%s을(를) 웨이브 %d에 추가했습니다.", ["zh-CN"] = "已将 %s 加入第 %d 波。", ["zh-TW"] = "已將 %s 加入第 %d 波。"},
    no_boss = {en = "No matching bosses found.", ja = "該当するボスがいません。", ko = "일치하는 보스가 없습니다.", ["zh-CN"] = "未找到匹配的 Boss。", ["zh-TW"] = "找不到符合的 Boss。"},
    boss_search_ph = {en = "Search boss name (e.g. Lamia, Roseblade, Huaxu)...", ja = "ボス名を検索(例: Lamia, Roseblade, Huaxu)...", ko = "보스 이름 검색 (예: Lamia, Roseblade, Huaxu)...", ["zh-CN"] = "搜索 Boss 名称(例如 Lamia、Roseblade、Huaxu)...", ["zh-TW"] = "搜尋 Boss 名稱(例如 Lamia、Roseblade、Huaxu)..."},
    card_mod = {en = "Arena & Combat Buff Modifiers", ja = "アリーナと戦闘バフの設定", ko = "아레나 및 전투 버프 설정", ["zh-CN"] = "场地与战斗增益设置", ["zh-TW"] = "場地與戰鬥增益設定"},
    card_mod_sub = {en = "Choose a Reform Balance arena (30162552-30162557) and fine-tune SimulateTrain ATK/HP buff tiers (0-6).", ja = "Reform Balanceのアリーナ(30162552〜30162557)を選び、SimulateTrainのATK/HPバフ段階(0〜6)を調整します。", ko = "Reform Balance 아레나(30162552~30162557)를 고르고 SimulateTrain ATK/HP 버프 단계(0~6)를 조정합니다.", ["zh-CN"] = "选择 Reform Balance 场地(30162552-30162557),并微调 SimulateTrain 的 ATK/HP 增益档位(0-6)。", ["zh-TW"] = "選擇 Reform Balance 場地(30162552-30162557),並微調 SimulateTrain 的 ATK/HP 增益檔位(0-6)。"},
    arena_label = {en = "Arena", ja = "アリーナ", ko = "아레나", ["zh-CN"] = "场地", ["zh-TW"] = "場地"},
    buff_off = {en = "0 (Off)", ja = "0 (なし)", ko = "0 (끔)", ["zh-CN"] = "0(关闭)", ["zh-TW"] = "0(關閉)"},
    buff_tier = {en = "Tier %d", ja = "段階%d", ko = "%d단계", ["zh-CN"] = "%d 档", ["zh-TW"] = "%d 檔"},
    atk_buff = {en = "ATK Buff (0-6)", ja = "ATKバフ (0-6)", ko = "ATK 버프 (0-6)", ["zh-CN"] = "ATK 增益 (0-6)", ["zh-TW"] = "ATK 增益 (0-6)"},
    hp_buff = {en = "HP Buff (0-6)", ja = "HPバフ (0-6)", ko = "HP 버프 (0-6)", ["zh-CN"] = "HP 增益 (0-6)", ["zh-TW"] = "HP 增益 (0-6)"},
    card_manual = {en = "Manual Enemy Override", ja = "敵の手動指定", ko = "적 수동 지정", ["zh-CN"] = "手动指定敌人", ["zh-TW"] = "手動指定敵人"},
    card_manual_sub = {en = "Add any NpcId with custom Level (1-2000), HP (1-500M), and Count (1-8).", ja = "任意のNpcIdを、レベル(1〜2000)・HP(1〜500M)・数(1〜8)を指定して追加します。", ko = "원하는 NpcId를 레벨(1~2000), HP(1~500M), 수량(1~8)을 지정해 추가합니다.", ["zh-CN"] = "可添加任意 NpcId,并自定义等级(1-2000)、HP(1-500M)与数量(1-8)。", ["zh-TW"] = "可加入任意 NpcId,並自訂等級(1-2000)、HP(1-500M)與數量(1-8)。"},
    wave_word = {en = "Wave", ja = "ウェーブ", ko = "웨이브", ["zh-CN"] = "波次", ["zh-TW"] = "波次"},
    wave_n = {en = "Wave %d", ja = "ウェーブ%d", ko = "웨이브 %d", ["zh-CN"] = "第 %d 波", ["zh-TW"] = "第 %d 波"},
    level_label = {en = "Level (1-2000)", ja = "レベル (1-2000)", ko = "레벨 (1-2000)", ["zh-CN"] = "等级 (1-2000)", ["zh-TW"] = "等級 (1-2000)"},
    count_label = {en = "Count", ja = "数", ko = "수량", ["zh-CN"] = "数量", ["zh-TW"] = "數量"},
    add_to_wave = {en = "Add to Wave", ja = "ウェーブに追加", ko = "웨이브에 추가", ["zh-CN"] = "加入波次", ["zh-TW"] = "加入波次"},
    err_enter_npc = {en = "Enter a valid NpcId (> 0).", ja = "有効なNpcId(1以上)を入力してください。", ko = "올바른 NpcId(0보다 큰 값)를 입력하세요.", ["zh-CN"] = "请输入有效的 NpcId(大于 0)。", ["zh-TW"] = "請輸入有效的 NpcId(大於 0)。"},
    err_level_between = {en = "Level must be between 1 and %s.", ja = "レベルは1〜%sで指定してください。", ko = "레벨은 1~%s 사이여야 합니다.", ["zh-CN"] = "等级必须在 1 到 %s 之间。", ["zh-TW"] = "等級必須介於 1 到 %s 之間。"},
    err_hp_between = {en = "HP must be between 1 and %s.", ja = "HPは1〜%sで指定してください。", ko = "HP는 1~%s 사이여야 합니다.", ["zh-CN"] = "HP 必须在 1 到 %s 之间。", ["zh-TW"] = "HP 必須介於 1 到 %s 之間。"},
    err_wave_has = {en = "Wave %d already has %d/%d enemies.", ja = "ウェーブ%dには既に敵が%d/%d体います。", ko = "웨이브 %d에는 이미 적이 %d/%d기 있습니다.", ["zh-CN"] = "第 %d 波已有 %d/%d 个敌人。", ["zh-TW"] = "第 %d 波已有 %d/%d 個敵人。"},
    added_x = {en = "Added %dx %s to Wave %d.", ja = "%d体の%sをウェーブ%dに追加しました。", ko = "%s %d기를 웨이브 %d에 추가했습니다.", ["zh-CN"] = "已将 %d 个 %s 加入第 %d 波。", ["zh-TW"] = "已將 %d 個 %s 加入第 %d 波。"},
    card_share = {en = "Share Code & Server Controls", ja = "共有コードとサーバー操作", ko = "공유 코드 및 서버 제어", ["zh-CN"] = "分享码与服务器操作", ["zh-TW"] = "分享碼與伺服器操作"},
    card_share_sub = {en = "Inspect, copy, or import raw AF1:... share codes, check Personal Bests, or disarm.", ja = "AF1:... 形式の共有コードの確認・コピー・読み込み、自己ベストの確認、解除ができます。", ko = "AF1:... 공유 코드를 확인·복사·가져오거나, 개인 최고 기록을 확인하고 해제할 수 있습니다.", ["zh-CN"] = "可查看、复制或导入原始 AF1:... 分享码,查询个人最佳记录,或解除预设。", ["zh-TW"] = "可檢視、複製或匯入原始 AF1:... 分享碼,查詢個人最佳紀錄,或解除預設。"},
    raw_code = {en = "Raw Share Code", ja = "共有コード(生)", ko = "원본 공유 코드", ["zh-CN"] = "原始分享码", ["zh-TW"] = "原始分享碼"},
    copy = {en = "Copy", ja = "コピー", ko = "복사", ["zh-CN"] = "复制", ["zh-TW"] = "複製"},
    import = {en = "Import", ja = "読み込み", ko = "가져오기", ["zh-CN"] = "导入", ["zh-TW"] = "匯入"},
    check_pb = {en = "Check PB", ja = "自己ベスト確認", ko = "최고 기록 확인", ["zh-CN"] = "查询最佳", ["zh-TW"] = "查詢最佳"},
    disarm = {en = "Disarm", ja = "解除", ko = "해제", ["zh-CN"] = "解除", ["zh-TW"] = "解除"},
    copied_af = {en = "Copied Arena Forge share code.", ja = "アリーナフォージの共有コードをコピーしました。", ko = "아레나 포지 공유 코드를 복사했습니다.", ["zh-CN"] = "已复制竞技场工坊分享码。", ["zh-TW"] = "已複製競技場工坊分享碼。"},
    imported_af = {en = "Imported Arena Forge encounter.", ja = "アリーナフォージの編成を読み込みました。", ko = "아레나 포지 전투를 가져왔습니다.", ["zh-CN"] = "已导入竞技场工坊战斗。", ["zh-TW"] = "已匯入競技場工坊戰鬥。"},
    card_log = {en = "Server Reply Log", ja = "サーバー応答ログ", ko = "서버 응답 로그", ["zh-CN"] = "服务器回复日志", ["zh-TW"] = "伺服器回覆日誌"},
    card_log_sub = {en = "Most recent 3 server replies for /arenaforge commands.", ja = "/arenaforge コマンドに対する直近3件のサーバー応答です。", ko = "/arenaforge 명령에 대한 최근 서버 응답 3건입니다.", ["zh-CN"] = "/arenaforge 命令最近的 3 条服务器回复。", ["zh-TW"] = "/arenaforge 指令最近的 3 則伺服器回覆。"},
    armed_manual = {en = "Armed! Open stage %s manually.", ja = "準備完了!ステージ%sを手動で開いてください。", ko = "준비 완료! 스테이지 %s을(를) 직접 여세요.", ["zh-CN"] = "已就绪!请手动打开关卡 %s。", ["zh-TW"] = "已就緒!請手動開啟關卡 %s。"},
}

local function tr(key, ...)
    return I18n.Translator(TEXT)(key, ...)
end

do
    local numerals = {"I", "II", "III", "IV", "V", "VI"}
    for index, arena in ipairs(ARENAS) do arena.name = tr("arena_name", numerals[index]) end
end

local RANDOMIZER_MODES = {
    {
        id = "balanced",
        name = tr("rand_balanced"),
        desc = tr("rand_balanced_desc"),
        color = U.Color(0.16, 0.44, 0.48, 1),
    },
    {
        id = "boss_rush",
        name = tr("rand_boss_rush"),
        desc = tr("rand_boss_rush_desc"),
        color = U.Color(0.62, 0.18, 0.24, 1),
    },
    {
        id = "swarm",
        name = tr("rand_swarm"),
        desc = tr("rand_swarm_desc"),
        color = U.Color(0.58, 0.32, 0.10, 1),
    },
    {
        id = "chaos",
        name = tr("rand_chaos"),
        desc = tr("rand_chaos_desc"),
        color = U.Color(0.42, 0.22, 0.62, 1),
    },
}

local DIFFICULTIES = {
    {
        id = 1,
        name = tr("diff_1"),
        shortDesc = tr("diff_desc_1"),
        level = 80,
        hpScale = 1.0,
        atkLevel = 0,
        hpLevel = 0,
        color = U.Color(0.16, 0.48, 0.26, 1),
        hex = "#1E6B38",
    },
    {
        id = 2,
        name = tr("diff_2"),
        shortDesc = tr("diff_desc_2"),
        level = 100,
        hpScale = 1.5,
        atkLevel = 2,
        hpLevel = 2,
        color = U.Color(0.16, 0.36, 0.62, 1),
        hex = "#23528F",
    },
    {
        id = 3,
        name = tr("diff_3"),
        shortDesc = tr("diff_desc_3"),
        level = 130,
        hpScale = 2.5,
        atkLevel = 4,
        hpLevel = 4,
        color = U.Color(0.68, 0.30, 0.08, 1),
        hex = "#9E4612",
    },
    {
        id = 4,
        name = tr("diff_4"),
        shortDesc = tr("diff_desc_4"),
        level = 160,
        hpScale = 4.0,
        atkLevel = 6,
        hpLevel = 6,
        color = U.Color(0.65, 0.11, 0.15, 1),
        hex = "#991A22",
    },
}

-- Hot reload re-runs this chunk: state, registered class delegation, templates, and chat wrapper survive in _G.
local state = rawget(_G, "XAscNetArenaForgeState")
if not state or not state.impl then
    state = {
        res = {},
        tpl = {},
        impl = {},
        replies = {},
        catalog = nil,
        catalogById = nil,
        stageNames = nil,
        stageId = STAGE_MIN,
        atkLevel = 2,
        hpLevel = 2,
        difficulty = 2,
        waves = {{}, {}, {}},
        form = {wave = 1, npcId = "", level = "100", hp = tostring(DEFAULT_HP), count = 1, search = ""},
        quickCode = "",
        importCode = "",
        bgmMode = "default",
        bgmCueId = nil,
        bgmName = "",
        bgmSearch = "",
        bgmCatalog = nil,
        lastRandomSummary = nil,
        armed = nil,
        cmdPending = nil,
        cmdWrapper = nil,
        activeTab = 1,
    }
    rawset(_G, "XAscNetArenaForgeState", state)
else
    -- Ensure new fields exist when hot-reloading over an older state table.
    if not state.difficulty then state.difficulty = 2 end
    if state.quickCode == nil then state.quickCode = "" end
    if state.importCode == nil then state.importCode = "" end
    if not state.bgmMode then state.bgmMode = "default" end
    if state.bgmName == nil then state.bgmName = "" end
    if state.bgmSearch == nil then state.bgmSearch = "" end
    if not state.waves then state.waves = {{}, {}, {}} end
    if not state.form then
        state.form = {wave = 1, npcId = "", level = "100", hp = tostring(DEFAULT_HP), count = 1, search = ""}
    end
end
local Ui = state.impl

local function trim(value)
    return (tostring(value or ""):match("^%s*(.-)%s*$"))
end

local function parseInt(value)
    local text = trim(value)
    if not text:match("^%d+$") then return nil end
    return math.floor(tonumber(text))
end

local function formatNumber(n)
    local s = tostring(math.floor(tonumber(n) or 0))
    local out = s:reverse():gsub("(%d%d%d)", "%1,"):reverse()
    return (out:gsub("^,", ""))
end

local function getDifficulty(id)
    local idx = id or state.difficulty or 2
    return DIFFICULTIES[idx] or DIFFICULTIES[2]
end

local function getArena(stageId)
    local sid = tonumber(stageId or state.stageId) or STAGE_MIN
    for _, arena in ipairs(ARENAS) do
        if arena.id == sid then return arena end
    end
    return ARENAS[1]
end

local function ensureRngSeeded()
    if state.rngSeeded then return end
    state.rngSeeded = true
    local okT, t = pcall(os.time)
    local frame = 0
    pcall(function() frame = U.Time.frameCount or 0 end)
    math.randomseed((okT and tonumber(t) or 12345) + frame * 31)
    math.random(); math.random(); math.random()
end

local function ensureBgmCatalog()
    if state.bgmCatalog and #state.bgmCatalog > 0 then return state.bgmCatalog end
    local list, seenCue = {}, {}
    pcall(function()
        local rows = nil
        local xmvca = rawget(_G, "XMVCA")
        local mp = xmvca and xmvca.XMusicPlayer
        if mp and type(mp.COGetMusicPlayerAlbumCOList) == "function" then
            rows = mp:COGetMusicPlayerAlbumCOList()
        end
        if type(rows) ~= "table" then
            local xtm = rawget(_G, "XTableManager")
            local xtable = rawget(_G, "XTable")
            if xtm and xtable and xtable.XTableMusicPlayerAlbum then
                rows = xtm.ReadByIntKey("Share/MiniActivity/MusicPlayer/MusicPlayerAlbum.tab", xtable.XTableMusicPlayerAlbum, "Id")
            end
        end
        if type(rows) == "table" then
            for _, row in pairs(rows) do
                local cueId = tonumber(row.CueId)
                if cueId and cueId > 0 and not row.IsDisable and not seenCue[cueId] then
                    seenCue[cueId] = true
                    local name = trim(row.Name)
                    if name == "" then name = "Track " .. tostring(cueId) end
                    list[#list + 1] = {
                        id = tonumber(row.Id) or cueId,
                        cueId = cueId,
                        name = name,
                        composer = trim(row.Composer),
                        priority = tonumber(row.Priority) or 0,
                    }
                end
            end
        end
    end)
    table.sort(list, function(a, b)
        if a.priority ~= b.priority then return a.priority > b.priority end
        return a.id < b.id
    end)
    state.bgmCatalog = list
    return list
end

local function searchBgmCatalog(query)
    local list = ensureBgmCatalog()
    local q = trim(query):lower()
    local out = {}
    for _, track in ipairs(list) do
        if q == ""
            or track.name:lower():find(q, 1, true)
            or track.composer:lower():find(q, 1, true)
            or tostring(track.cueId):find(q, 1, true) then
            out[#out + 1] = track
            if #out >= 6 then break end
        end
    end
    return out
end

local function formatBgmLabel()
    if state.bgmMode == "random" then
        return tr("bgm_label_random")
    elseif state.bgmMode == "custom" and state.bgmCueId then
        return string.format("%s (Cue %d)", state.bgmName ~= "" and state.bgmName or tr("bgm_custom"), state.bgmCueId)
    end
    return tr("bgm_default")
end

local function resolveBgmForLaunch()
    if state.bgmMode == "custom" and state.bgmCueId then
        return state.bgmCueId, state.bgmName
    elseif state.bgmMode == "random" then
        local list = ensureBgmCatalog()
        if #list > 0 then
            ensureRngSeeded()
            local picked = list[math.random(1, #list)]
            return picked.cueId, picked.name
        end
    end
    return nil, nil
end

local function previewBgm(cueId, name)
    local audio = rawget(_G, "XLuaAudioManager")
    if audio and audio.PlayAudioByType and audio.SoundType then
        local ok = pcall(audio.PlayAudioByType, audio.SoundType.Music, cueId)
        if ok then
            showToast(tr("bgm_preview", tostring(name or cueId)), false)
            return
        end
    end
    showToast(tr("audio_unavail"), true)
end

local function waveEnemyCount(wave)
    local total = 0
    for _, entry in ipairs(wave) do
        total = total + (entry.count or 1)
    end
    return total
end

local function totalEnemyCount(waves)
    local src = waves or state.waves
    local total, activeWaves = 0, 0
    for w = 1, MAX_WAVES do
        local c = waveEnemyCount(src[w] or {})
        if c > 0 then
            total = total + c
            activeWaves = activeWaves + 1
        end
    end
    return total, activeWaves
end

--region Replies & Commands
local function renderLog(ui)
    if not ui or XTool.UObjIsNil(ui.ReplyLog) then return end
    local lines = {}
    for i = #state.replies, math.max(1, #state.replies - LOG_LINES + 1), -1 do
        local reply = state.replies[i]
        local text = (reply.text:gsub("%s*\n%s*", "  "))
        local color = reply.error and "#8A1212" or (i == #state.replies and "#000000" or "#333333")
        lines[#lines + 1] = "<color=" .. color .. ">" .. text .. "</color>"
    end
    ui.ReplyLog.text = #lines > 0 and table.concat(lines, "\n") or tr("noreply")
end

local function addLog(text, isError)
    table.insert(state.replies, {text = tostring(text or ""), error = isError == true})
    renderLog(state.ui)
end

local function showToast(text, isError)
    local manager = rawget(_G, "XUiManager")
    if manager then
        local show = isError and manager.TipError or manager.TipMsg
        if show then pcall(show, text) end
    end
end

local function showReply(text, isError)
    addLog(text, isError)
    showToast(text, isError)
end

local function installChatListener(chat)
    if chat.NotifyChatMessage == state.cmdWrapper then return end
    local inner = chat.NotifyChatMessage
    state.cmdWrapper = function(message, ...)
        local pending = state.cmdPending
        if pending and type(message) == "table" and message.SenderId == FEEDBACK_SENDER then
            state.cmdPending = nil
            pending.callback(tostring(message.Content or ""), false)
        end
        return inner(message, ...)
    end
    chat.NotifyChatMessage = state.cmdWrapper
end

local function isErrorReply(text)
    local lower = trim(text):lower()
    return lower == ""
        or lower:match("^error")
        or lower:match("^invalid")
        or lower:match("^unknown")
        or lower:match("^usage")
        or lower:match("^failed")
        or lower:match("^cannot")
        or lower:match("^missing")
end

local function sendCommand(line, callback)
    local data = rawget(_G, "XDataCenter")
    local chat = data and data.ChatManager
    local player = rawget(_G, "XPlayer")
    if not (chat and chat.SendChat and player and player.Id) then
        local msg = tr("err_chat")
        if callback then callback(msg, true) else showReply(msg, true) end
        return false
    end
    installChatListener(chat)
    addLog(tr("sending", line), false)
    local pending = {callback = callback or showReply}
    state.cmdPending = pending
    chat.SendChat({
        ChannelType = ChatChannelType.World,
        MsgType = ChatMsgType.Normal,
        Content = "/" .. line,
        TargetIds = {player.Id},
    })
    local scheduler = rawget(_G, "XScheduleManager")
    if scheduler and scheduler.ScheduleOnce then
        scheduler.ScheduleOnce(function()
            if state.cmdPending == pending then
                state.cmdPending = nil
                pending.callback(tr("err_timeout"), true)
            end
        end, TIMEOUT_SECONDS * (scheduler.SECOND or 1000))
    end
    return true
end
--endregion

--region Dynamic Boss & Enemy Catalog
local function getStageName(stageId)
    if not stageId or stageId <= 0 then return nil end
    local mvca = rawget(_G, "XMVCA")
    local fuben = mvca and mvca.XFuben
    if fuben then
        if fuben.GetStageName then
            local ok, name = pcall(fuben.GetStageName, fuben, stageId)
            if ok and type(name) == "string" then
                local clean = trim(name)
                if clean ~= "" then return clean end
            end
        end
        if fuben.GetStageCfg then
            local ok, cfg = pcall(fuben.GetStageCfg, fuben, stageId)
            if ok and type(cfg) == "table" and type(cfg.Name) == "string" then
                local clean = trim(cfg.Name)
                if clean ~= "" then return clean end
            end
        end
    end
    local fubenCfg = rawget(_G, "XFubenConfigs")
    if fubenCfg and fubenCfg.GetStageName then
        local ok, name = pcall(fubenCfg.GetStageName, stageId)
        if ok and type(name) == "string" then
            local clean = trim(name)
            if clean ~= "" then return clean end
        end
    end
    return nil
end

local function extractLabel(raw)
    if type(raw) == "string" then return trim(raw) end
    if type(raw) == "table" then
        local parts = {}
        for _, v in ipairs(raw) do
            local s = trim(v)
            if s ~= "" then parts[#parts + 1] = s end
        end
        return table.concat(parts, "/")
    end
    return ""
end

local function ensureCatalog()
    if state.catalog and #state.catalog > 0 then return state.catalog end
    local byId = {}
    local tableMgr = rawget(_G, "XTableManager")
    local xtable = rawget(_G, "XTable")
    local simLoaded = 0

    -- 1. SimulateTrainMonster.tab: localized boss names via StageId + NpcId/NpcLevel arrays.
    if tableMgr and xtable and xtable.XTableSimulateTrainMonster then
        local ok, rows = pcall(tableMgr.ReadByIntKey,
            "Share/Fuben/SimulateTrain/SimulateTrainMonster.tab",
            xtable.XTableSimulateTrainMonster, "Id")
        if ok and type(rows) == "table" then
            for id, row in pairs(rows) do
                local stageLabel = row.StageId and getStageName(row.StageId) or nil
                local fallbackName = "Boss #" .. tostring(id)
                local name = stageLabel or fallbackName
                local npcIds = type(row.NpcId) == "table" and row.NpcId or {row.NpcId}
                local npcLevels = type(row.NpcLevel) == "table" and row.NpcLevel or {row.NpcLevel}
                for idx, rawNpcId in ipairs(npcIds) do
                    local npcId = tonumber(rawNpcId)
                    if npcId and npcId > 0 then
                        npcId = math.floor(npcId)
                        local lv = math.floor(tonumber(npcLevels[idx]) or tonumber(npcLevels[1]) or 100)
                        if lv < 1 then lv = 100 elseif lv > MAX_LEVEL then lv = MAX_LEVEL end
                        local existing = byId[npcId]
                        if not existing or lv > existing.level then
                            byId[npcId] = {
                                npcId = npcId,
                                name = name,
                                level = lv,
                                hp = DEFAULT_HP,
                                hasTableHp = false,
                                label = tr("boss_tag"),
                                isBoss = true,
                            }
                            simLoaded = simLoaded + 1
                        end
                    end
                end
            end
        else
            local log = rawget(_G, "XLog")
            if log then log.Warning("[ArenaForge] SimulateTrainMonster load failed: " .. tostring(rows)) end
        end
    end

    -- 1b. Fallback: if ReadByIntKey returned nothing (e.g. table already consumed or edition diff),
    -- read directly from XPracticeConfigs' already-initialized SimulateTrainMonster cache.
    if simLoaded == 0 then
        local practice = rawget(_G, "XPracticeConfigs")
        if practice and practice.GetSimulateTrainMonsterStageId and practice.GetSimulateTrainMonsterNpcId then
            for _, range in ipairs({{2001, 2120}, {3001, 3200}}) do
                for id = range[1], range[2] do
                    local okS, stageId = pcall(practice.GetSimulateTrainMonsterStageId, id)
                    local okN, rawNpcs = pcall(practice.GetSimulateTrainMonsterNpcId, id)
                    if okS and type(stageId) == "number" and stageId > 0 and okN and rawNpcs then
                        local name = getStageName(stageId) or ("Boss #" .. tostring(id))
                        local npcIds = type(rawNpcs) == "table" and rawNpcs or {rawNpcs}
                        for _, rawNpcId in ipairs(npcIds) do
                            local npcId = tonumber(rawNpcId)
                            if npcId and npcId > 0 then
                                npcId = math.floor(npcId)
                                if not byId[npcId] then
                                    byId[npcId] = {
                                        npcId = npcId,
                                        name = name,
                                        level = 100,
                                        hp = DEFAULT_HP,
                                        hasTableHp = false,
                                        label = tr("boss_tag"),
                                        isBoss = true,
                                    }
                                end
                            end
                        end
                    end
                end
            end
        end
    end

    -- 2. ReformEnemyTarget.tab: Name, NpcId, Level, Hp, Label.
    if tableMgr and xtable and xtable.XTableReformEnemyTarget then
        local ok, rows = pcall(tableMgr.ReadByIntKey,
            "Share/Fuben/Reform/ReformEnemyTarget.tab",
            xtable.XTableReformEnemyTarget, "Id")
        if ok and type(rows) == "table" then
            for _, row in pairs(rows) do
                local npcId = tonumber(row.NpcId)
                if npcId and npcId > 0 then
                    npcId = math.floor(npcId)
                    local name = trim(row.Name)
                    local lv = math.floor(tonumber(row.Level) or 100)
                    if lv < 1 then lv = 100 elseif lv > MAX_LEVEL then lv = MAX_LEVEL end
                    local rawHp = math.floor(tonumber(row.Hp) or 0)
                    local hp = rawHp > 0 and math.min(rawHp, MAX_HP) or DEFAULT_HP
                    local label = extractLabel(row.Label)
                    local isBoss = label:upper():find("BOSS", 1, true) ~= nil
                    local existing = byId[npcId]
                    if not existing then
                        byId[npcId] = {
                            npcId = npcId,
                            name = name ~= "" and name or ("Enemy #" .. tostring(npcId)),
                            level = lv,
                            hp = hp,
                            hasTableHp = rawHp > 0,
                            label = label,
                            isBoss = isBoss,
                        }
                    else
                        if rawHp > 0 and not existing.hasTableHp then
                            existing.hp = math.min(rawHp, MAX_HP)
                            existing.hasTableHp = true
                        end
                        if name ~= "" and existing.name:match("^Boss #") then
                            existing.name = name
                        end
                        if isBoss then existing.isBoss = true end
                        if existing.label == "" and label ~= "" then existing.label = label end
                    end
                end
            end
        else
            local log = rawget(_G, "XLog")
            if log then log.Warning("[ArenaForge] ReformEnemyTarget load failed: " .. tostring(rows)) end
        end
    end

    local list = {}
    for _, entry in pairs(byId) do
        entry.key = (entry.name .. " " .. entry.label .. " " .. tostring(entry.npcId)):lower()
        list[#list + 1] = entry
    end
    table.sort(list, function(a, b)
        if a.isBoss ~= b.isBoss then return a.isBoss end
        local an, bn = a.name:lower(), b.name:lower()
        if an ~= bn then return an < bn end
        return a.npcId < b.npcId
    end)

    if #list > 0 then
        state.catalog = list
        state.catalogById = byId
    end
    return list
end

local function searchCatalog(query)
    local catalog = ensureCatalog()
    local text = trim(query):lower()
    local found = {}
    if text == "" then
        local seenName = {}
        for _, entry in ipairs(catalog) do
            local nk = entry.name:lower()
            if not seenName[nk] then
                seenName[nk] = true
                found[#found + 1] = entry
                if #found >= SEARCH_LIMIT then break end
            end
        end
        return found
    end
    local exactId = tonumber(text:match("^%d+$"))
    for _, entry in ipairs(catalog) do
        if not exactId and #found >= SEARCH_LIMIT then break end
        if exactId and entry.npcId == exactId then
            table.insert(found, 1, entry)
        elseif #found < SEARCH_LIMIT and entry.key:find(text, 1, true) then
            found[#found + 1] = entry
        end
    end
    while #found > SEARCH_LIMIT do found[#found] = nil end
    return found
end

local function resolveNpcName(npcId)
    ensureCatalog()
    local entry = state.catalogById and state.catalogById[npcId]
    return entry and entry.name or ("Boss #" .. tostring(npcId))
end

local function computeBossStats(entry, diff)
    local baseHp = (entry and entry.hp and entry.hp > 0) and entry.hp or DEFAULT_HP
    local hp = math.floor(baseHp * (diff.hpScale or 1.0))
    if hp < 1 then hp = 1 elseif hp > MAX_HP then hp = MAX_HP end
    local lv = diff.level or (entry and entry.level) or 100
    if lv < 1 then lv = 1 elseif lv > MAX_LEVEL then lv = MAX_LEVEL end
    return lv, hp
end

local function applyDifficultyToEncounter(diff)
    state.difficulty = diff.id
    state.atkLevel = diff.atkLevel
    state.hpLevel = diff.hpLevel
    ensureCatalog()
    for w = 1, MAX_WAVES do
        for _, slot in ipairs(state.waves[w]) do
            local catEntry = state.catalogById and state.catalogById[slot.npcId]
            local lv, hp = computeBossStats(catEntry, diff)
            slot.level = lv
            slot.hp = hp
        end
    end
end

local function ensureStageOptions()
    if state.stageNames then return state.stageNames end
    local options = {}
    for id = STAGE_MIN, STAGE_MAX do
        local name = getStageName(id)
        options[#options + 1] = {
            id = id,
            label = name and (tostring(id) .. " - " .. name) or ("Arena " .. tostring(id)),
        }
    end
    state.stageNames = options
    return options
end
--endregion

--region Share Code Codec & Launch
local function formatShareCode()
    local waveParts = {}
    local outIdx = 0
    for w = 1, MAX_WAVES do
        local wave = state.waves[w]
        if #wave > 0 then
            local total = waveEnemyCount(wave)
            if total > MAX_WAVE_ENEMIES then
                return nil, tr("err_wave_exceeds", w, MAX_WAVE_ENEMIES)
            end
            outIdx = outIdx + 1
            local items = {}
            for _, entry in ipairs(wave) do
                if (entry.count or 1) > 1 then
                    items[#items + 1] = string.format("%d@%dx%d*%d", entry.npcId, entry.level, entry.hp, entry.count)
                else
                    items[#items + 1] = string.format("%d@%dx%d", entry.npcId, entry.level, entry.hp)
                end
            end
            waveParts[#waveParts + 1] = string.format("w%d=%s", outIdx, table.concat(items, ","))
        end
    end
    if #waveParts == 0 then
        return nil, tr("err_add_boss")
    end
    return string.format("AF1:%d:a%d:h%d:%s", state.stageId, state.atkLevel, state.hpLevel, table.concat(waveParts, ";"))
end

local function parseShareCode(raw)
    local code = trim(raw)
    local sStage, sAtk, sHp, body = code:match("^AF1:(%d+):a(%d+):h(%d+):(.+)$")
    if not sStage then
        return nil, tr("err_format")
    end
    local stageId, atkLevel, hpLevel = tonumber(sStage), tonumber(sAtk), tonumber(sHp)
    if stageId < STAGE_MIN or stageId > STAGE_MAX then
        return nil, tr("err_stage_range", STAGE_MIN, STAGE_MAX)
    end
    if atkLevel < 0 or atkLevel > BUFF_MAX or hpLevel < 0 or hpLevel > BUFF_MAX then
        return nil, tr("err_buff_range")
    end
    local waves = {{}, {}, {}}
    local seen = {}
    local nonEmpty = 0
    for segment in (body .. ";"):gmatch("([^;]*);") do
        if segment ~= "" then
            local wStr, entriesStr = segment:match("^w([1-3])=(.+)$")
            if not wStr then
                return nil, tr("err_segment", segment)
            end
            local wIdx = tonumber(wStr)
            if seen[wIdx] then
                return nil, tr("err_dup_wave", wStr)
            end
            seen[wIdx] = true
            local waveTotal = 0
            for item in (entriesStr .. ","):gmatch("([^,]*),") do
                if item == "" then return nil, tr("err_empty_entry", wStr) end
                local nStr, lStr, hStr, cStr = item:match("^(%d+)@(%d+)x(%d+)%*(%d+)$")
                if not nStr then
                    nStr, lStr, hStr = item:match("^(%d+)@(%d+)x(%d+)$")
                    cStr = "1"
                end
                if not nStr then
                    return nil, tr("err_enemy_entry", item)
                end
                local npcId, lv, hp, cnt = tonumber(nStr), tonumber(lStr), tonumber(hStr), tonumber(cStr)
                if npcId < 1 then return nil, tr("err_npc") end
                if lv < 1 or lv > MAX_LEVEL then return nil, tr("err_level_range", MAX_LEVEL) end
                if hp < 1 or hp > MAX_HP then return nil, tr("err_hp_range", MAX_HP) end
                if cnt < 1 or cnt > MAX_WAVE_ENEMIES then return nil, tr("err_count_range", MAX_WAVE_ENEMIES) end
                waveTotal = waveTotal + cnt
                if waveTotal > MAX_WAVE_ENEMIES then
                    return nil, tr("err_wave_total", wIdx, MAX_WAVE_ENEMIES)
                end
                table.insert(waves[wIdx], {npcId = npcId, level = lv, hp = hp, count = cnt})
            end
            if waveTotal > 0 then nonEmpty = nonEmpty + 1 end
        end
    end
    if nonEmpty < 1 or nonEmpty > MAX_WAVES then
        return nil, tr("err_wave_count")
    end
    return {stageId = stageId, atkLevel = atkLevel, hpLevel = hpLevel, waves = waves}
end

local function armAndLaunch(code, targetStageId, activeWaves, totalEnemies)
    local bgmCueId, bgmName = resolveBgmForLaunch()
    sendCommand("arenaforge arm " .. code, function(reply, isErr)
        local failed = isErr or isErrorReply(reply)
        showReply(reply, failed)
        if not failed then
            state.armed = {
                active = true,
                code = code,
                stageId = targetStageId,
                waves = activeWaves or 1,
                enemies = totalEnemies or 1,
                bgmCueId = bgmCueId,
                bgmName = bgmName,
            }
            pcall(XLuaUiManager.Close, UI_NAME)
            -- Reform Balance stages (Type 44) read XReform2ndManager.GetTeam(rootStageId) inside PreFight;
            -- pass that exact team to UiBattleRoleRoom so player squad edits are what enter battle.
            local team = nil
            pcall(function()
                local rootId = XMVCA.XReform and XMVCA.XReform:GetRootStageId(targetStageId) or targetStageId
                team = XDataCenter.Reform2ndManager and XDataCenter.Reform2ndManager.GetTeam(rootId) or nil
            end)
            local ok, openErr = pcall(XLuaUiManager.Open, "UiBattleRoleRoom", targetStageId, team)
            if not ok then
                local log = rawget(_G, "XLog")
                if log then log.Error("Arena Forge: failed to open UiBattleRoleRoom: " .. tostring(openErr)) end
                showToast(tr("armed_manual", tostring(targetStageId)), true)
            end
        end
    end)
end

local function launchCurrentEncounter()
    local code, err = formatShareCode()
    if not code then
        showReply(err, true)
        return
    end
    local totalEnemies, activeWaves = totalEnemyCount()
    state.importCode = code
    armAndLaunch(code, state.stageId, activeWaves, totalEnemies)
end

local function rollRandomEncounter(modeId)
    ensureRngSeeded()
    local catalog = ensureCatalog()
    if #catalog == 0 then
        showToast(tr("catalog_empty"), true)
        return false
    end
    local bosses, mobs = {}, {}
    for _, entry in ipairs(catalog) do
        if entry.isBoss then bosses[#bosses + 1] = entry else mobs[#mobs + 1] = entry end
    end
    if #bosses == 0 then bosses = catalog end
    if #mobs == 0 then mobs = catalog end

    local pickedArena = ARENAS[math.random(1, #ARENAS)]
    state.stageId = pickedArena.id

    local diffIdx = state.difficulty or 2
    local waveCount = 2
    if modeId == "boss_rush" then
        waveCount = 3
        diffIdx = math.random(2, 3)
    elseif modeId == "swarm" then
        waveCount = math.random(2, 3)
        diffIdx = math.random(1, 2)
    elseif modeId == "chaos" then
        waveCount = math.random(1, 3)
        diffIdx = math.random(1, #DIFFICULTIES)
        state.bgmMode = "random"
    end
    local diff = getDifficulty(diffIdx)
    state.difficulty = diff.id
    state.atkLevel = diff.atkLevel
    state.hpLevel = diff.hpLevel
    state.waves = {{}, {}, {}}

    local function pickFrom(pool)
        return pool[math.random(1, #pool)]
    end

    local function pushEntry(w, entry, cnt)
        local lv, hp = computeBossStats(entry, diff)
        local cur = waveEnemyCount(state.waves[w])
        local addCnt = math.min(cnt or 1, MAX_WAVE_ENEMIES - cur)
        if addCnt <= 0 then return end
        for _, existing in ipairs(state.waves[w]) do
            if existing.npcId == entry.npcId and existing.level == lv and existing.hp == hp then
                existing.count = (existing.count or 1) + addCnt
                return
            end
        end
        table.insert(state.waves[w], {npcId = entry.npcId, level = lv, hp = hp, count = addCnt})
    end

    for w = 1, waveCount do
        if modeId == "boss_rush" then
            local n = (w == waveCount) and 2 or math.random(1, 2)
            for _ = 1, n do pushEntry(w, pickFrom(bosses), 1) end
        elseif modeId == "swarm" then
            local slots = math.random(4, 6)
            while slots > 0 do
                local grp = math.min(slots, math.random(1, 3))
                pushEntry(w, pickFrom(mobs), grp)
                slots = slots - grp
            end
        elseif modeId == "chaos" then
            local n = math.random(2, 4)
            for _ = 1, n do
                local pool = (math.random(1, 100) <= 65) and bosses or mobs
                pushEntry(w, pickFrom(pool), 1)
            end
        else -- balanced
            if w < waveCount then
                pushEntry(w, pickFrom(mobs), math.random(2, 3))
                pushEntry(w, pickFrom(bosses), 1)
            else
                pushEntry(w, pickFrom(bosses), math.random(1, 2))
            end
        end
    end

    local code = formatShareCode() or ""
    local totalEnemies, activeWaves = totalEnemyCount()
    state.importCode = code
    state.quickCode = code
    state.lastRandomSummary = tr("random_summary",
        pickedArena.name, diff.name, activeWaves, totalEnemies, tr("rand_" .. modeId))
    return true
end
--endregion

--region Dynamic Presets
local function buildPresets()
    local catalog = ensureCatalog()
    local bosses, mobs = {}, {}
    local seenBossName, seenMobName = {}, {}
    for _, entry in ipairs(catalog) do
        local nameKey = entry.name:lower()
        if entry.isBoss then
            if not seenBossName[nameKey] then
                seenBossName[nameKey] = true
                bosses[#bosses + 1] = entry
            end
        else
            if not seenMobName[nameKey] then
                seenMobName[nameKey] = true
                mobs[#mobs + 1] = entry
            end
        end
    end
    if #bosses < 5 then
        for _, entry in ipairs(catalog) do
            if #bosses >= 5 then break end
            bosses[#bosses + 1] = entry
        end
    end
    if #mobs < 3 then
        for _, entry in ipairs(catalog) do
            if #mobs >= 3 then break end
            mobs[#mobs + 1] = entry
        end
    end
    if #bosses == 0 then return {} end

    local function pick(list, idx)
        return list[((idx - 1) % #list) + 1]
    end
    local function entryOf(e, diff, count)
        local lv, hp = computeBossStats(e, diff)
        return {npcId = e.npcId, level = lv, hp = hp, count = count or 1}
    end

    local b1, b2, b3, b4, b5 = pick(bosses, 1), pick(bosses, 2), pick(bosses, 3), pick(bosses, 4), pick(bosses, 5)
    local m1, m2, m3 = pick(mobs, 1), pick(mobs, 2), pick(mobs, 3)

    local dHard = DIFFICULTIES[2]
    local dNight = DIFFICULTIES[3]
    local dHell = DIFFICULTIES[4]

    return {
        {
            name = tr("preset_dual"),
            difficulty = dHard,
            waveLabel = tr("wave_label_1"),
            bossesDesc = string.format("%s + %s", b1.name, b2.name),
            atkLevel = dHard.atkLevel,
            hpLevel = dHard.hpLevel,
            waves = {
                {entryOf(b1, dHard, 1), entryOf(b2, dHard, 1)},
                {},
                {},
            },
        },
        {
            name = tr("preset_gauntlet"),
            difficulty = dHard,
            waveLabel = tr("wave_label_3"),
            bossesDesc = string.format("W1: %s  |  W2: %s  |  W3: %s + %s", b1.name, b2.name, b3.name, b4.name),
            atkLevel = 3,
            hpLevel = 3,
            waves = {
                {entryOf(b1, dHard, 1)},
                {entryOf(b2, dHard, 1)},
                {entryOf(b3, dHard, 1), entryOf(b4, dHard, 1)},
            },
        },
        {
            name = tr("preset_triple"),
            difficulty = dNight,
            waveLabel = tr("wave_label_1"),
            bossesDesc = tr("desc_triple", b1.name, b2.name, b3.name),
            atkLevel = dNight.atkLevel,
            hpLevel = dNight.hpLevel,
            waves = {
                {entryOf(b1, dNight, 1), entryOf(b2, dNight, 1), entryOf(b3, dNight, 1)},
                {},
                {},
            },
        },
        {
            name = tr("preset_nightmare"),
            difficulty = dNight,
            waveLabel = tr("wave_label_3"),
            bossesDesc = string.format("W1: %s + %s  |  W2: %s + %s  |  W3: %s + %s",
                b2.name, b3.name, b4.name, b5.name, b1.name, b2.name),
            atkLevel = 5,
            hpLevel = 5,
            waves = {
                {entryOf(b2, dNight, 1), entryOf(b3, dNight, 1)},
                {entryOf(b4, dNight, 1), entryOf(b5, dNight, 1)},
                {entryOf(b1, dNight, 1), entryOf(b2, dNight, 1)},
            },
        },
        {
            name = tr("preset_hellfire"),
            difficulty = dHell,
            waveLabel = tr("wave_label_3"),
            bossesDesc = string.format("W1: 4x %s + 4x %s  |  W2: 2x %s + %s  |  W3: %s + %s",
                m1.name, m2.name, m3.name, b1.name, b2.name, b3.name),
            atkLevel = dHell.atkLevel,
            hpLevel = dHell.hpLevel,
            waves = {
                {entryOf(m1, dHell, 4), entryOf(m2, dHell, 4)},
                {entryOf(m3, dHell, 2), entryOf(b1, dHell, 1)},
                {entryOf(b2, dHell, 1), entryOf(b3, dHell, 1)},
            },
        },
    }
end
--endregion

--region Prefab Parts & UI Builders
local function asset(url)
    if not state.res[url] then state.res[url] = CS.XResourceManager.Load(url) end
    local res = state.res[url]
    return res and res.Asset and res.Asset.transform or nil
end

local function tryAsset(url)
    if type(url) ~= "string" or url == "" then return nil end
    local ok, trf = pcall(asset, url)
    if ok and trf then return trf, url end
    return nil
end

local function componentUrl(key)
    local configs = rawget(_G, "XUiConfigs")
    if configs and type(configs.GetComponentUrl) == "function" then
        local ok, url = pcall(configs.GetComponentUrl, key)
        if ok and type(url) == "string" and url ~= "" then return url end
    end
    return nil
end

local function resolvePanelOtherUrl()
    if not isAndroid then return PREFAB_OTHER end
    for _, url in ipairs({
        componentUrl("UiSetPanelOther"),
        "Assets/Product/Ui/ComponentPrefab/Set/PanelOther.prefab",
        componentUrl("UiSetPanelOtherPC"),
        PREFAB_OTHER,
    }) do
        if tryAsset(url) then return url end
    end
    return nil
end

local function template(name, url, path)
    if XTool.UObjIsNil(state.tpl[name]) then
        local root = asset(url)
        local found = root and root:Find(path)
        assert(found, "Arena Forge: game prefab part missing: " .. tostring(url) .. " / " .. tostring(path))
        state.tpl[name] = found.gameObject
    end
    return state.tpl[name]
end

local function tryTemplate(name, candidates)
    if not XTool.UObjIsNil(state.tpl[name]) then return state.tpl[name] end
    for _, item in ipairs(candidates) do
        local root = item.url and tryAsset(item.url)
        if root then
            local found = item.path and root:Find(item.path) or nil
            if not found and item.component then
                local comp = root.gameObject:GetComponentInChildren(item.component, true)
                if comp then found = comp.transform end
            end
            if found then
                state.tpl[name] = found.gameObject
                return state.tpl[name]
            end
        end
    end
    return nil
end

local function fallbackHost()
    if XTool.UObjIsNil(state.fallbackRoot) then
        local go = U.GameObject("AscNetArenaForgeFallbackTemplates")
        go:SetActive(false)
        U.Object.DontDestroyOnLoad(go)
        state.fallbackRoot = go
    end
    return state.fallbackRoot.transform
end

local function fallbackFont()
    if state.fallbackFont then return state.fallbackFont end
    local texts = U.Resources.FindObjectsOfTypeAll(typeof(UI.Text))
    for i = 0, texts.Length - 1 do
        if texts[i] and texts[i].font then
            state.fallbackFont = texts[i].font
            return state.fallbackFont
        end
    end
    return nil
end

local function makeFallbackTemplates()
    local host = fallbackHost()
    local font = fallbackFont()
    local function createObj(name, parent)
        local go = U.GameObject(name)
        local rect = go:AddComponent(typeof(U.RectTransform))
        rect:SetParent(parent or host, false)
        return go, rect
    end
    if XTool.UObjIsNil(state.tpl.label) then
        local go = createObj("FallbackLabel")
        local txt = go:AddComponent(typeof(UI.Text))
        txt.font, txt.fontSize, txt.color = font, 40, U.Color(0.1, 0.1, 0.1, 1)
        state.tpl.label = go
    end
    if XTool.UObjIsNil(state.tpl.block) then
        local go = createObj("FallbackBlock")
        go:AddComponent(typeof(UI.Image)).color = U.Color(1, 1, 1, 0.88)
        state.tpl.block = go
    end
    if XTool.UObjIsNil(state.tpl.rule) then
        local go = createObj("FallbackRule")
        go:AddComponent(typeof(UI.Image)).color = U.Color(0.8, 0.8, 0.8, 1)
        state.tpl.rule = go
    end
    if XTool.UObjIsNil(state.tpl.input) then
        local go, rect = createObj("FallbackInput")
        go:AddComponent(typeof(UI.Image)).color = U.Color(0.95, 0.95, 0.95, 1)
        local phGo, phRect = createObj("Placeholder", rect)
        phRect.anchorMin, phRect.anchorMax = U.Vector2(0, 0), U.Vector2(1, 1)
        phRect.offsetMin, phRect.offsetMax = U.Vector2(14, 0), U.Vector2(-14, 0)
        local ph = phGo:AddComponent(typeof(UI.Text))
        ph.font, ph.fontSize, ph.color = font, 24, U.Color(0.5, 0.5, 0.5, 1)
        ph.alignment = U.TextAnchor.MiddleLeft
        local txtGo, txtRect = createObj("Text", rect)
        txtRect.anchorMin, txtRect.anchorMax = U.Vector2(0, 0), U.Vector2(1, 1)
        txtRect.offsetMin, txtRect.offsetMax = U.Vector2(14, 0), U.Vector2(-14, 0)
        local txt = txtGo:AddComponent(typeof(UI.Text))
        txt.font, txt.fontSize, txt.color = font, 24, U.Color(0.1, 0.1, 0.1, 1)
        txt.alignment = U.TextAnchor.MiddleLeft
        local input = go:AddComponent(typeof(UI.InputField))
        input.textComponent, input.placeholder = txt, ph
        state.tpl.input = go
    end
    if XTool.UObjIsNil(state.tpl.btnBlack) then
        local go, rect = createObj("FallbackBtn")
        go:AddComponent(typeof(UI.Image)).color = U.Color(0.12, 0.12, 0.14, 1)
        go:AddComponent(typeof(UI.Button))
        local txtGo, txtRect = createObj("Text", rect)
        txtRect.anchorMin, txtRect.anchorMax = U.Vector2(0, 0), U.Vector2(1, 1)
        local txt = txtGo:AddComponent(typeof(UI.Text))
        txt.font, txt.fontSize, txt.color = font, 28, U.Color(1, 1, 1, 1)
        txt.alignment = U.TextAnchor.MiddleCenter
        state.tpl.btnBlack = go
    end
    if XTool.UObjIsNil(state.tpl.select) then
        local go, rect = createObj("FallbackSelect")
        go:AddComponent(typeof(UI.Image)).color = U.Color(0.95, 0.95, 0.95, 1)
        local capGo, capRect = createObj("Label", rect)
        capRect.anchorMin, capRect.anchorMax = U.Vector2(0, 0), U.Vector2(1, 1)
        local cap = capGo:AddComponent(typeof(UI.Text))
        cap.font, cap.fontSize, cap.color = font, 24, U.Color(0.1, 0.1, 0.1, 1)
        cap.alignment = U.TextAnchor.MiddleLeft
        local tplGo, tplRect = createObj("Template", rect)
        tplGo:SetActive(false)
        tplRect.anchorMin, tplRect.anchorMax = U.Vector2(0, 0), U.Vector2(1, 0)
        tplRect.pivot = U.Vector2(0.5, 1)
        tplRect.sizeDelta = U.Vector2(0, 260)
        tplGo:AddComponent(typeof(UI.Image)).color = U.Color(0.98, 0.98, 0.98, 1)
        local scroll = tplGo:AddComponent(typeof(UI.ScrollRect))
        local vpGo, vpRect = createObj("Viewport", tplRect)
        vpRect.anchorMin, vpRect.anchorMax = U.Vector2(0, 0), U.Vector2(1, 1)
        vpGo:AddComponent(typeof(UI.Image))
        vpGo:AddComponent(typeof(UI.Mask)).showMaskGraphic = false
        local cntGo, cntRect = createObj("Content", vpRect)
        cntRect.anchorMin, cntRect.anchorMax = U.Vector2(0, 1), U.Vector2(1, 1)
        cntRect.pivot = U.Vector2(0.5, 1)
        cntRect.sizeDelta = U.Vector2(0, 56)
        local itemGo, itemRect = createObj("Item", cntRect)
        itemRect.anchorMin, itemRect.anchorMax = U.Vector2(0, 0.5), U.Vector2(1, 0.5)
        itemRect.sizeDelta = U.Vector2(0, 56)
        itemGo:AddComponent(typeof(UI.Toggle))
        local itemLblGo, itemLblRect = createObj("Item Label", itemRect)
        itemLblRect.anchorMin, itemLblRect.anchorMax = U.Vector2(0, 0), U.Vector2(1, 1)
        itemLblRect.offsetMin = U.Vector2(16, 0)
        local itemLbl = itemLblGo:AddComponent(typeof(UI.Text))
        itemLbl.font, itemLbl.fontSize, itemLbl.color = font, 24, U.Color(0.1, 0.1, 0.1, 1)
        itemLbl.alignment = U.TextAnchor.MiddleLeft
        scroll.viewport, scroll.content = vpRect, cntRect
        local dd = go:AddComponent(typeof(UI.Dropdown))
        dd.targetGraphic = go:GetComponent(typeof(UI.Image))
        dd.template, dd.captionText, dd.itemText = tplRect, cap, itemLbl
        state.tpl.select = go
    end
end

local function clone(name, parent)
    local go = U.Object.Instantiate(state.tpl[name], parent)
    go:SetActive(true)
    return go
end

local function loadTemplates()
    if not isAndroid then
        template("label", PREFAB_OTHER, OTHER_ROWS .. "LoadingSet/Label")
        template("block", PREFAB_OTHER, OTHER_ROWS .. "LoadingSet/DescriptionType1/Image")
        template("rule", PREFAB_OTHER, "Biaoti/Image")
        template("select", XUiConfigs.GetComponentUrl("UiSetPanelGraphicsSetPC"), "Jiemian/Shezhi/Array/TGroupResolution/DrdSort")
        template("input", PREFAB_NUMBER, "SafeAreaContentPane/InputField")
        template("btnBlack", PREFAB_SET, "SafeAreaContentPane/PanelMainSet/BtnRightDown/BtnSave")
        return
    end
    local otherUrl = resolvePanelOtherUrl()
    tryTemplate("label", {
        {url = otherUrl, path = OTHER_ROWS .. "LoadingSet/Label"},
        {url = otherUrl, path = "ScrollView/Viewport/PanelContent/LoadingSet/Label"},
    })
    tryTemplate("block", {
        {url = otherUrl, path = OTHER_ROWS .. "LoadingSet/DescriptionType1/Image"},
        {url = otherUrl, path = "ScrollView/Viewport/PanelContent/LoadingSet/DescriptionType1/Image"},
    })
    tryTemplate("rule", {
        {url = otherUrl, path = "Biaoti/Image"},
    })
    tryTemplate("select", {
        {url = componentUrl("UiSetPanelGraphicsSet"), path = "Jiemian/Shezhi/Array/TGroupResolution/DrdSort", component = typeof(UI.Dropdown)},
        {url = componentUrl("UiSetPanelGraphicsSetPC"), path = "Jiemian/Shezhi/Array/TGroupResolution/DrdSort", component = typeof(UI.Dropdown)},
        {url = "Assets/Product/Ui/ComponentPrefab/Set/PanelGraphicsSet.prefab", component = typeof(UI.Dropdown)},
        {url = "Assets/Product/Ui/ComponentPrefab/Set/PanelGraphicsSetPC.prefab", component = typeof(UI.Dropdown)},
    })
    tryTemplate("input", {
        {url = PREFAB_NUMBER, path = "SafeAreaContentPane/InputField", component = typeof(UI.InputField)},
    })
    tryTemplate("btnBlack", {
        {url = PREFAB_SET, path = "SafeAreaContentPane/PanelMainSet/BtnRightDown/BtnSave", component = typeof(CS.XUiComponent.XUiButton)},
    })
    makeFallbackTemplates()
end

local function object(name, parent)
    local go = U.GameObject(name)
    local rect = go:AddComponent(typeof(U.RectTransform))
    rect:SetParent(parent, false)
    return go, rect
end

local function layoutElement(go, width, height, flexible)
    local layout = go:GetComponent(typeof(UI.LayoutElement)) or go:AddComponent(typeof(UI.LayoutElement))
    if width then layout.minWidth, layout.preferredWidth = width, width end
    if height then layout.minHeight, layout.preferredHeight = height, height end
    layout.flexibleWidth = flexible or 0
    layout.flexibleHeight = 0
    return layout
end

local function group(go, vertical, spacing, left, top, right, bottom)
    local component = go:AddComponent(vertical and typeof(UI.VerticalLayoutGroup) or typeof(UI.HorizontalLayoutGroup))
    component.spacing = spacing or 0
    component.padding = U.RectOffset(left or 0, right or left or 0, top or 0, bottom or top or 0)
    component.childControlWidth, component.childControlHeight = true, true
    component.childForceExpandWidth, component.childForceExpandHeight = false, false
    return component
end

local function clearChildren(parent)
    for i = parent.childCount - 1, 0, -1 do
        local child = parent:GetChild(i).gameObject
        child:SetActive(false)
        U.Object.Destroy(child)
    end
end

local function words(parent, value, size, color)
    local go = clone("label", parent)
    local text = go:GetComponent(typeof(UI.Text))
    text.fontSize = size
    text.color = color or text.color
    text.horizontalOverflow = U.HorizontalWrapMode.Wrap
    text.verticalOverflow = U.VerticalWrapMode.Overflow
    text.alignment = U.TextAnchor.MiddleLeft
    text.raycastTarget = false
    text.supportRichText = true
    text.text = value
    local fitter = go:GetComponent(typeof(UI.ContentSizeFitter))
    if fitter then fitter.enabled = false end
    return text
end

local function actionButton(parent, label, width, height, color, fontSize, callback)
    local go, rect = object("ActionBtn", parent)
    go:AddComponent(typeof(UI.Image)).color = color or COLOR_DARK
    layoutElement(go, width or 150, height or 60)
    group(go, true, 0, 12, 8, 12, 8).childForceExpandWidth = true
    local txt = words(rect, label, fontSize or 26, U.Color(1, 1, 1, 1))
    txt.alignment = U.TextAnchor.MiddleCenter
    go:AddComponent(typeof(UI.Button)).onClick:AddListener(callback)
    return go, txt
end

local function addCard(content, name, title, subtitle)
    local go, rect = object(name, content)
    local back = clone("block", rect)
    back:AddComponent(typeof(UI.LayoutElement)).ignoreLayout = true
    back.transform:SetAsFirstSibling()
    local stretch = back:GetComponent(typeof(U.RectTransform))
    stretch.anchorMin, stretch.anchorMax = U.Vector2(0, 0), U.Vector2(1, 1)
    stretch.offsetMin, stretch.offsetMax = U.Vector2.zero, U.Vector2.zero
    group(go, true, 0).childForceExpandWidth = true

    local head, headRect = object("Head", rect)
    head:AddComponent(typeof(UI.Image)).color = U.Color(0, 0, 0, 1)
    group(head, true, 4, 28, 14).childForceExpandWidth = true
    words(headRect, title, 34, U.Color(1, 1, 1, 1))
    local subText = nil
    if subtitle and subtitle ~= "" then
        subText = words(headRect, subtitle, 22, U.Color(0.84, 0.84, 0.84, 1))
    end
    return rect, subText
end

local function addRule(card)
    local rule = clone("rule", card)
    layoutElement(rule, nil, 2)
end

local function addFieldCell(parent, labelText, width, flexible)
    local go, rect = object("Field", parent)
    group(go, true, 4).childForceExpandWidth = true
    layoutElement(go, width, nil, flexible or 0)
    if labelText and labelText ~= "" then
        local label = words(rect, labelText, 22, U.Color(0.2, 0.2, 0.2, 1))
        label.alignment = U.TextAnchor.LowerLeft
        layoutElement(label.gameObject, nil, 32)
    end
    return rect
end

local function addInputField(parent, labelText, width, flexible, opts)
    local rect = addFieldCell(parent, labelText, width, flexible)
    local go = clone("input", rect)
    layoutElement(go, nil, opts.height or 68)
    local input = go:GetComponent(typeof(UI.InputField))
    input.contentType = opts.numeric and UI.InputField.ContentType.IntegerNumber or UI.InputField.ContentType.Standard
    input.characterLimit = opts.limit or 40
    local placeholder = input.placeholder:GetComponent(typeof(UI.Text))
    placeholder.fontSize = 24
    placeholder.alignment = U.TextAnchor.MiddleLeft
    local pr = placeholder.rectTransform
    pr.anchorMin, pr.anchorMax = U.Vector2(0, 0), U.Vector2(1, 1)
    pr.offsetMin, pr.offsetMax = U.Vector2(14, 0), U.Vector2(-14, 0)
    placeholder.text = opts.placeholder or ""
    if input.textComponent then
        input.textComponent.fontSize = 24
        input.textComponent.alignment = U.TextAnchor.MiddleLeft
        local tr = input.textComponent.rectTransform
        tr.anchorMin, tr.anchorMax = U.Vector2(0, 0), U.Vector2(1, 1)
        tr.offsetMin, tr.offsetMax = U.Vector2(14, 0), U.Vector2(-14, 0)
    end
    input.text = tostring(opts.value or "")
    if opts.onChange then
        input.onValueChanged:AddListener(opts.onChange)
    end
    return input
end

local function addDropdown(parent, labelText, width, flexible, items, selectedValue, onSelect)
    local rect = addFieldCell(parent, labelText, width, flexible)
    local go = clone("select", rect)
    layoutElement(go, nil, 78)
    local dropdown = go:GetComponent(typeof(UI.Dropdown))
    dropdown.onValueChanged:RemoveAllListeners()
    dropdown:ClearOptions()
    local selectedIdx = 0
    for i, item in ipairs(items) do
        local option = UI.Dropdown.OptionData()
        option.text = item.label
        dropdown.options:Add(option)
        if item.value == selectedValue then selectedIdx = i - 1 end
    end
    dropdown.value = selectedIdx
    dropdown:RefreshShownValue()
    dropdown.onValueChanged:AddListener(function(index)
        local chosen = items[index + 1]
        if chosen and onSelect then onSelect(chosen.value) end
    end)
    local caption = dropdown.captionText
    local face = caption.rectTransform
    face.anchorMin, face.anchorMax = U.Vector2(0, 0), U.Vector2(1, 1)
    face.offsetMin, face.offsetMax = U.Vector2(14, 0), U.Vector2(-44, 0)
    caption.resizeTextForBestFit = true
    caption.resizeTextMinSize = 16
    caption.resizeTextMaxSize = caption.fontSize

    -- Re-anchor both Arrow children to the right edge so the chevron never spills out of narrow dropdowns.
    local rootTf = go.transform
    for i = 0, rootTf.childCount - 1 do
        local child = rootTf:GetChild(i)
        if child.name == "Arrow" then
            local ar = child:GetComponent(typeof(U.RectTransform))
            if ar then
                ar.anchorMin, ar.anchorMax = U.Vector2(1, 0.5), U.Vector2(1, 0.5)
                ar.pivot = U.Vector2(0.5, 0.5)
                ar.anchoredPosition = U.Vector2(-22, 0)
                ar.sizeDelta = U.Vector2(24, 15)
            end
        end
    end

    -- Align the dropdown popup template & item labels to match the dropdown's actual width.
    local tplTf = rootTf:Find("Template")
    if tplTf then
        local tr = tplTf:GetComponent(typeof(U.RectTransform))
        if tr then
            tr.anchorMin, tr.anchorMax = U.Vector2(0, 0), U.Vector2(1, 0)
            tr.pivot = U.Vector2(0.5, 1)
            tr.anchoredPosition = U.Vector2(0, -2)
            tr.sizeDelta = U.Vector2(0, 320)
        end
        local vp = tplTf:Find("Viewport")
        if vp then
            local vr = vp:GetComponent(typeof(U.RectTransform))
            if vr then
                vr.anchorMin, vr.anchorMax = U.Vector2(0, 0), U.Vector2(1, 1)
                vr.offsetMin, vr.offsetMax = U.Vector2(0, 0), U.Vector2(0, 0)
            end
            local item = vp:Find("Content/Item")
            if item then
                local ir = item:GetComponent(typeof(U.RectTransform))
                if ir then
                    ir.anchorMin, ir.anchorMax = U.Vector2(0, 1), U.Vector2(1, 1)
                    ir.offsetMin = U.Vector2(0, -68)
                    ir.offsetMax = U.Vector2(0, 0)
                end
                local itemLbl = item:Find("ItemLabel")
                if itemLbl then
                    local lr = itemLbl:GetComponent(typeof(U.RectTransform))
                    if lr then
                        lr.anchorMin, lr.anchorMax = U.Vector2(0, 0), U.Vector2(1, 1)
                        lr.offsetMin, lr.offsetMax = U.Vector2(14, 0), U.Vector2(-14, 0)
                    end
                end
            end
        end
    end
    return dropdown
end
--endregion

--region Tab 1: Quick Play
local function buildQuickPlayTab(self)
    -- Card 0: Randomizer Mode
    local randCard, randSubText = addCard(self.Content, "RandomizerCard", tr("rand_title"),
        state.lastRandomSummary or tr("rand_sub"))
    for idx, mode in ipairs(RANDOMIZER_MODES) do
        if idx > 1 then addRule(randCard) end
        local rRow, rRect = object("RandRow" .. idx, randCard)
        group(rRow, false, 14, 28, 12).childAlignment = U.TextAnchor.MiddleLeft

        local infoGo, infoRect = object("RandInfo", rRect)
        group(infoGo, true, 3).childForceExpandWidth = true
        layoutElement(infoGo, 430, nil, 1)
        words(infoRect, mode.name, 26, U.Color(0.08, 0.08, 0.08, 1))
        words(infoRect, mode.desc, 21, U.Color(0.35, 0.35, 0.35, 1))

        local chosenMode = mode
        actionButton(rRect, tr("roll"), 125, isAndroid and 68 or 58, chosenMode.color, 23, function()
            if rollRandomEncounter(chosenMode.id) then
                if randSubText and not XTool.UObjIsNil(randSubText) then
                    randSubText.text = state.lastRandomSummary
                end
                showToast(tr("rolled_msg", chosenMode.name), false)
            end
        end)
        actionButton(rRect, tr("roll_fight"), 185, isAndroid and 68 or 58, COLOR_FIGHT, 23, function()
            if rollRandomEncounter(chosenMode.id) then
                launchCurrentEncounter()
            end
        end)
    end
    local pad0 = object("Pad", randCard)
    layoutElement(pad0, nil, 8)

    -- Card 1: Featured Boss Rushes (1-click FIGHT!)
    local presets = buildPresets()
    local rushCard = addCard(self.Content, "FeaturedRushesCard", tr("rush_title"), tr("rush_sub"))

    if #presets == 0 then
        local emptyRow, emptyRect = object("NoPresets", rushCard)
        group(emptyRow, true, 0, 28, 18).childForceExpandWidth = true
        words(emptyRect, tr("rush_empty"), 24, U.Color(0.4, 0.4, 0.4, 1))
    else
        for idx, preset in ipairs(presets) do
            if idx > 1 then addRule(rushCard) end
            local pRow, pRect = object("PresetRow" .. idx, rushCard)
            group(pRow, false, 20, 28, 14).childAlignment = U.TextAnchor.MiddleLeft

            local infoGo, infoRect = object("Info", pRect)
            group(infoGo, true, 4).childForceExpandWidth = true
            layoutElement(infoGo, 500, nil, 1)

            local headerLine = string.format("%s   <color=%s>[%s · %s]</color>",
                preset.name, preset.difficulty.hex, preset.difficulty.name, preset.waveLabel)
            words(infoRect, headerLine, 28, U.Color(0.08, 0.08, 0.08, 1))
            words(infoRect, preset.bossesDesc, 22, U.Color(0.35, 0.35, 0.35, 1))

            local chosen = preset
            actionButton(pRect, tr("fight"), 180, isAndroid and 74 or 68, COLOR_FIGHT, 28, function()
                state.difficulty = chosen.difficulty.id
                state.atkLevel = chosen.atkLevel
                state.hpLevel = chosen.hpLevel
                state.waves = {{}, {}, {}}
                for w = 1, MAX_WAVES do
                    for _, e in ipairs(chosen.waves[w] or {}) do
                        table.insert(state.waves[w], {npcId = e.npcId, level = e.level, hp = e.hp, count = e.count})
                    end
                end
                launchCurrentEncounter()
            end)
        end
    end

    local pad1 = object("Pad", rushCard)
    layoutElement(pad1, nil, 10)

    -- Card 2: Play a Friend's Code
    local friendCard = addCard(self.Content, "FriendCodeCard", tr("friend_title"), tr("friend_sub"))

    local codeRow, codeRect = object("FriendCodeRow", friendCard)
    group(codeRow, false, 16, 28, 18).childAlignment = U.TextAnchor.MiddleLeft

    local codeInput = addInputField(codeRect, nil, 500, 1, {
        numeric = false,
        limit = 256,
        height = isAndroid and 74 or 68,
        placeholder = "AF1:30162552:a2:h2:w1=...",
        value = state.quickCode,
        onChange = function(v) state.quickCode = v end,
    })

    actionButton(codeRect, tr("paste"), 150, isAndroid and 74 or 68, COLOR_DARK, 26, function()
        local clip = trim(U.GUIUtility.systemCopyBuffer)
        if clip == "" then
            showToast(tr("clip_empty"), true)
            return
        end
        state.quickCode = clip
        if codeInput then codeInput.text = clip end
        showToast(tr("pasted"), false)
    end)

    actionButton(codeRect, tr("fight"), 180, isAndroid and 74 or 68, COLOR_FIGHT, 28, function()
        local raw = codeInput and codeInput.text or state.quickCode
        local parsed, err = parseShareCode(raw)
        if not parsed then
            showReply(err, true)
            return
        end
        state.stageId = parsed.stageId
        state.atkLevel = parsed.atkLevel
        state.hpLevel = parsed.hpLevel
        state.waves = parsed.waves
        local canonical = formatShareCode() or trim(raw)
        state.quickCode = canonical
        state.importCode = canonical
        local totalEnemies, activeWaves = totalEnemyCount()
        armAndLaunch(canonical, state.stageId, activeWaves, totalEnemies)
    end)

    local pad2 = object("Pad", friendCard)
    layoutElement(pad2, nil, 10)
end
--endregion

--region Tab 2: Build Fight
local function formatWaveSummary(wave)
    if #wave == 0 then return nil end
    local parts = {}
    for _, entry in ipairs(wave) do
        parts[#parts + 1] = string.format("%s x%d", resolveNpcName(entry.npcId), entry.count or 1)
    end
    return table.concat(parts, ", ")
end

local function buildComposerTab(self)
    local activeDiff = getDifficulty()

    -- Card 1: Difficulty Preset Selector
    local diffCard, diffSubText = addCard(self.Content, "DifficultyCard", tr("card_diff"),
        string.format("%s — %s", activeDiff.name, activeDiff.shortDesc))

    local diffRow, diffRect = object("DiffRow", diffCard)
    group(diffRow, false, 16, 28, 16).childAlignment = U.TextAnchor.MiddleLeft

    local diffButtons = {}
    local renderEncounter -- forward declared so difficulty change refreshes encounter subtitle too

    local function refreshDifficultyVisuals()
        local current = getDifficulty()
        if diffSubText and not XTool.UObjIsNil(diffSubText) then
            diffSubText.text = string.format("%s — %s", current.name, current.shortDesc)
        end
        for _, item in ipairs(diffButtons) do
            local isSelected = (item.diff.id == current.id)
            local img = item.go:GetComponent(typeof(UI.Image))
            if img then
                img.color = isSelected and item.diff.color or COLOR_MUTED
            end
            if item.txt then
                item.txt.text = isSelected and ("● " .. item.diff.name) or item.diff.name
            end
        end
    end

    for _, diff in ipairs(DIFFICULTIES) do
        local chosen = diff
        local isSelected = (chosen.id == activeDiff.id)
        local btnGo, btnTxt = actionButton(
            diffRect,
            isSelected and ("● " .. chosen.name) or chosen.name,
            200, 50,
            isSelected and chosen.color or COLOR_MUTED,
            25,
            function()
                applyDifficultyToEncounter(chosen)
                refreshDifficultyVisuals()
                if renderEncounter then renderEncounter() end
                showToast(tr("diff_toast", chosen.name, chosen.shortDesc), false)
            end
        )
        layoutElement(btnGo, 180, 50, 1)
        diffButtons[#diffButtons + 1] = {diff = chosen, go = btnGo, txt = btnTxt}
    end

    -- Card 1b: Arena & Music Selection
    local currentArena = getArena()
    local envCard, envSubText = addCard(self.Content, "ArenaMusicCard", tr("card_env"),
        tr("env_sub", currentArena.name, currentArena.scene, formatBgmLabel()))

    local arenaRow, arenaRect = object("ArenaRow", envCard)
    group(arenaRow, false, 10, 28, 12).childAlignment = U.TextAnchor.MiddleLeft

    local arenaButtons = {}
    local function refreshEnvVisuals()
        local a = getArena()
        if envSubText and not XTool.UObjIsNil(envSubText) then
            envSubText.text = tr("env_sub", a.name, a.scene, formatBgmLabel())
        end
        for _, item in ipairs(arenaButtons) do
            local sel = (item.arena.id == a.id)
            local img = item.go:GetComponent(typeof(UI.Image))
            if img then img.color = sel and COLOR_PRIMARY or COLOR_MUTED end
            if item.txt then item.txt.text = sel and ("● " .. item.arena.name) or item.arena.name end
        end
    end

    for _, arena in ipairs(ARENAS) do
        local chosen = arena
        local sel = (chosen.id == currentArena.id)
        local aGo, aTxt = actionButton(arenaRect, sel and ("● " .. chosen.name) or chosen.name, 130, 48,
            sel and COLOR_PRIMARY or COLOR_MUTED, 21, function()
                state.stageId = chosen.id
                refreshEnvVisuals()
                showToast(tr("arena_toast", chosen.name, chosen.scene), false)
            end)
        layoutElement(aGo, 120, 48, 1)
        arenaButtons[#arenaButtons + 1] = {arena = chosen, go = aGo, txt = aTxt}
    end

    addRule(envCard)

    local bgmModeRow, bgmModeRect = object("BgmModeRow", envCard)
    group(bgmModeRow, false, 12, 28, 10).childAlignment = U.TextAnchor.MiddleLeft

    local bgmDefaultGo, bgmRandomGo
    local function refreshBgmButtons()
        if bgmDefaultGo then
            local img = bgmDefaultGo:GetComponent(typeof(UI.Image))
            if img then img.color = (state.bgmMode == "default") and COLOR_PRIMARY or COLOR_MUTED end
        end
        if bgmRandomGo then
            local img = bgmRandomGo:GetComponent(typeof(UI.Image))
            if img then img.color = (state.bgmMode == "random") and COLOR_ACCENT or COLOR_MUTED end
        end
        refreshEnvVisuals()
    end

    bgmDefaultGo = actionButton(bgmModeRect, tr("bgm_default"), 185, 56,
        state.bgmMode == "default" and COLOR_PRIMARY or COLOR_MUTED, 21, function()
            state.bgmMode = "default"
            state.bgmCueId = nil
            state.bgmName = ""
            refreshBgmButtons()
            showToast(tr("bgm_toast_default"), false)
        end)
    bgmRandomGo = actionButton(bgmModeRect, tr("bgm_btn_random"), 185, 56,
        state.bgmMode == "random" and COLOR_ACCENT or COLOR_MUTED, 21, function()
            state.bgmMode = "random"
            refreshBgmButtons()
            showToast(tr("bgm_toast_random"), false)
        end)

    local bgmMatchesGo, bgmMatchesRect
    local function renderBgmMatches(query)
        if not bgmMatchesRect then return end
        clearChildren(bgmMatchesRect)
        if trim(query) == "" and state.bgmMode ~= "custom" then
            UI.LayoutRebuilder.ForceRebuildLayoutImmediate(self.Content)
            return
        end
        local tracks = searchBgmCatalog(query)
        if #tracks == 0 then
            local emptyGo, emptyRect = object("NoBgm", bgmMatchesRect)
            emptyGo:AddComponent(typeof(UI.Image)).color = U.Color(0.93, 0.93, 0.93, 1)
            group(emptyGo, true, 0, 14, 8, 14, 8).childForceExpandWidth = true
            words(emptyRect, tr("bgm_none"), 22, U.Color(0.35, 0.35, 0.35, 1))
        else
            for _, track in ipairs(tracks) do
                local chosen = track
                local isPicked = (state.bgmMode == "custom" and state.bgmCueId == chosen.cueId)
                local tGo, tRect = object("BgmRow", bgmMatchesRect)
                tGo:AddComponent(typeof(UI.Image)).color = isPicked and U.Color(0.86, 0.91, 0.98, 1) or U.Color(0.93, 0.93, 0.94, 1)
                group(tGo, false, 10, 14, 6, 12, 6).childAlignment = U.TextAnchor.MiddleLeft
                local label = chosen.composer ~= ""
                    and string.format("%s  <color=#555555>— %s</color>", chosen.name, chosen.composer)
                    or chosen.name
                local lblText = words(tRect, label, 22, U.Color(0.08, 0.08, 0.08, 1))
                layoutElement(lblText.gameObject, 320, nil, 1)
                actionButton(tRect, tr("preview"), 115, 42, COLOR_DARK, 20, function()
                    previewBgm(chosen.cueId, chosen.name)
                end)
                actionButton(tRect, isPicked and tr("selected") or tr("select"), 120, 42,
                    isPicked and COLOR_ACCENT or COLOR_PRIMARY, 20, function()
                        state.bgmMode = "custom"
                        state.bgmCueId = chosen.cueId
                        state.bgmName = chosen.name
                        refreshBgmButtons()
                        renderBgmMatches(state.bgmSearch)
                        showToast(tr("bgm_selected", chosen.name), false)
                    end)
            end
        end
        UI.LayoutRebuilder.ForceRebuildLayoutImmediate(self.Content)
    end

    addInputField(bgmModeRect, nil, 300, 1, {
        numeric = false,
        limit = 50,
        height = 56,
        placeholder = tr("bgm_search_ph"),
        value = state.bgmSearch,
        onChange = function(v)
            state.bgmSearch = v
            renderBgmMatches(v)
        end,
    })

    bgmMatchesGo, bgmMatchesRect = object("BgmMatches", envCard)
    group(bgmMatchesGo, true, 5, 28, 0, 28, 10).childForceExpandWidth = true
    renderBgmMatches(state.bgmSearch)

    state.activeWave = state.activeWave or 1
    local renderMatches

    -- Card 2: Your Encounter
    local encounterCard, encounterSubText = addCard(self.Content, "EncounterCard", tr("card_enc"),
        tr("enc_hint"))

    local encounterBody, encounterBodyRect = object("EncounterBody", encounterCard)
    group(encounterBody, true, 5, 28, 8, 28, 6).childForceExpandWidth = true

    renderEncounter = function()
        clearChildren(encounterBodyRect)
        local totalEnemies, activeWaves = totalEnemyCount()
        local currentDiff = getDifficulty()
        if encounterSubText and not XTool.UObjIsNil(encounterSubText) then
            if totalEnemies == 0 then
                encounterSubText.text = tr("enc_none", state.activeWave)
            else
                encounterSubText.text = tr("enc_ready",
                    activeWaves, totalEnemies, currentDiff.name, state.activeWave)
            end
        end

        for w = 1, MAX_WAVES do
            local wave = state.waves[w]
            local waveCount = waveEnemyCount(wave)
            local summary = formatWaveSummary(wave)
            local isActiveWave = (state.activeWave == w)

            local wBox, wRect = object("WaveBox" .. w, encounterBodyRect)
            local wBg = wBox:AddComponent(typeof(UI.Image))
            wBg.color = isActiveWave and U.Color(0.86, 0.91, 0.98, 1) or U.Color(0.94, 0.94, 0.95, 1)
            local wBtn = wBox:AddComponent(typeof(UI.Button))
            wBtn.targetGraphic = wBg
            local waveTarget = w
            wBtn.onClick:AddListener(function()
                state.activeWave = waveTarget
                renderEncounter()
                if renderMatches then renderMatches(state.form.search or "") end
                if self.Scroll and not XTool.UObjIsNil(self.Scroll) then
                    self.Scroll.verticalNormalizedPosition = 0
                end
            end)
            group(wBox, true, 4, 16, 8, 16, 8).childForceExpandWidth = true

            local prefix = isActiveWave and "▶ " or ""
            if not summary then
                words(wRect,
                    tr("wave_empty", prefix, w),
                    23, isActiveWave and U.Color(0.08, 0.25, 0.52, 1) or U.Color(0.25, 0.25, 0.25, 1))
            else
                words(wRect,
                    tr("wave_filled", prefix, w, waveCount, MAX_WAVE_ENEMIES, summary),
                    23, isActiveWave and U.Color(0.06, 0.20, 0.45, 1) or U.Color(0.08, 0.08, 0.08, 1))

                for idx, entry in ipairs(wave) do
                    local eRow, eRect = object("EntryRow", wRect)
                    group(eRow, false, 12, 12, 2).childAlignment = U.TextAnchor.MiddleLeft
                    local label = words(eRect,
                        string.format("• %s  x%d", resolveNpcName(entry.npcId), entry.count or 1),
                        21, U.Color(0.18, 0.18, 0.18, 1))
                    layoutElement(label.gameObject, 300, nil, 1)

                    local waveIndex, entryIndex = w, idx
                    actionButton(eRect, "×", 52, 38, COLOR_DANGER, 24, function()
                        table.remove(state.waves[waveIndex], entryIndex)
                        renderEncounter()
                    end)
                end
            end
        end
        UI.LayoutRebuilder.ForceRebuildLayoutImmediate(self.Content)
    end

    renderEncounter()

    addRule(encounterCard)
    local actionRow, actionRect = object("EncounterActions", encounterCard)
    group(actionRow, false, 16, 28, 10).childAlignment = U.TextAnchor.MiddleLeft

    actionButton(actionRect, tr("clear"), 130, 54, COLOR_MUTED, 24, function()
        state.waves = {{}, {}, {}}
        renderEncounter()
        showToast(tr("cleared"), false)
    end)

    actionButton(actionRect, tr("copy_code"), 180, 54, COLOR_PRIMARY, 24, function()
        local code, err = formatShareCode()
        if not code then
            showReply(err, true)
            return
        end
        U.GUIUtility.systemCopyBuffer = code
        state.importCode = code
        state.quickCode = code
        showToast(tr("copied_friends"), false)
        addLog(tr("log_copied", code), false)
    end)

    if state.desyncAi == nil then state.desyncAi = true end
    local desyncBtnGo, desyncBtnTxt
    desyncBtnGo, desyncBtnTxt = actionButton(
        actionRect,
        state.desyncAi and tr("desync_on") or tr("desync_off"),
        200, 54,
        state.desyncAi and COLOR_PRIMARY or COLOR_MUTED,
        22,
        function()
            state.desyncAi = not state.desyncAi
            desyncBtnTxt.text = state.desyncAi and tr("desync_on") or tr("desync_off")
            local img = desyncBtnGo:GetComponent(typeof(UI.Image))
            if img then img.color = state.desyncAi and COLOR_PRIMARY or COLOR_MUTED end
            showToast(state.desyncAi and tr("desync_on_toast") or tr("desync_off_toast"), false)
        end
    )

    layoutElement(object("Spacer", actionRect), 0, 0, 1)

    actionButton(actionRect, tr("fight"), 210, 54, COLOR_FIGHT, 26, function()
        launchCurrentEncounter()
    end)

    -- Card 3: Add Bosses (click row for active wave, or + W1 / + W2 / + W3)
    local catalogCount = #ensureCatalog()
    local bossCard = addCard(self.Content, "AddBossesCard", tr("card_add"),
        catalogCount > 0
            and tr("boss_loaded", catalogCount)
            or tr("boss_none_loaded"))

    local searchRow, searchRect = object("BossSearchRow", bossCard)
    group(searchRow, false, 16, 28, 10).childForceExpandWidth = true

    local matchesGo, matchesRect = object("BossMatches", bossCard)
    group(matchesGo, true, 6, 28, 0, 28, 14).childForceExpandWidth = true

    local function addBossToWave(entry, waveIdx)
        local currentCount = waveEnemyCount(state.waves[waveIdx])
        if currentCount + 1 > MAX_WAVE_ENEMIES then
            showToast(tr("wave_full", waveIdx, currentCount, MAX_WAVE_ENEMIES), true)
            return
        end
        local diff = getDifficulty()
        local lv, hp = computeBossStats(entry, diff)
        local merged = false
        for _, existing in ipairs(state.waves[waveIdx]) do
            if existing.npcId == entry.npcId and existing.level == lv and existing.hp == hp then
                existing.count = (existing.count or 1) + 1
                merged = true
                break
            end
        end
        if not merged then
            table.insert(state.waves[waveIdx], {npcId = entry.npcId, level = lv, hp = hp, count = 1})
        end
        state.activeWave = waveIdx
        renderEncounter()
        showToast(tr("added_wave", entry.name, waveIdx), false)
    end

    renderMatches = function(query)
        clearChildren(matchesRect)
        local found = searchCatalog(query)
        if #found == 0 then
            local emptyGo, emptyRect = object("NoMatch", matchesRect)
            emptyGo:AddComponent(typeof(UI.Image)).color = U.Color(0.93, 0.93, 0.93, 1)
            group(emptyGo, true, 0, 16, 10, 16, 10).childForceExpandWidth = true
            words(emptyRect, tr("no_boss"), 24, U.Color(0.35, 0.35, 0.35, 1))
        else
            for _, entry in ipairs(found) do
                local chosen = entry
                local rowGo, rowRect = object("BossRow", matchesRect)
                local rowBg = rowGo:AddComponent(typeof(UI.Image))
                rowBg.color = U.Color(0.93, 0.93, 0.94, 1)
                local rowBtn = rowGo:AddComponent(typeof(UI.Button))
                rowBtn.targetGraphic = rowBg
                rowBtn.onClick:AddListener(function()
                    addBossToWave(chosen, state.activeWave or 1)
                end)
                group(rowGo, false, 10, 16, 6, 12, 6).childAlignment = U.TextAnchor.MiddleLeft

                local tag = entry.isBoss and "  <color=#8A1212>[" .. tr("boss_tag") .. "]</color>"
                    or (entry.label ~= "" and ("  <color=#555555>[" .. entry.label .. "]</color>") or "")
                local nameText = words(rowRect, entry.name .. tag, 24, U.Color(0.08, 0.08, 0.08, 1))
                layoutElement(nameText.gameObject, 320, nil, 1)

                local aw = state.activeWave or 1
                actionButton(rowRect, "+ W1", 96, 46, aw == 1 and COLOR_PRIMARY or COLOR_DARK, 22, function() addBossToWave(chosen, 1) end)
                actionButton(rowRect, "+ W2", 96, 46, aw == 2 and COLOR_PRIMARY or COLOR_DARK, 22, function() addBossToWave(chosen, 2) end)
                actionButton(rowRect, "+ W3", 96, 46, aw == 3 and COLOR_PRIMARY or COLOR_DARK, 22, function() addBossToWave(chosen, 3) end)
            end
        end
        UI.LayoutRebuilder.ForceRebuildLayoutImmediate(self.Content)
    end

    addInputField(searchRect, nil, 600, 1, {
        numeric = false,
        limit = 60,
        height = 66,
        placeholder = tr("boss_search_ph"),
        value = state.form.search,
        onChange = function(value)
            state.form.search = value
            renderMatches(value)
        end,
    })
    renderMatches(state.form.search)
end
--endregion

--region Tab 3: Advanced
local function buildAdvancedTab(self)
    local inputs = {}

    -- Card 1: Arena & Combat Buff Modifiers
    local modCard = addCard(self.Content, "AdvModifiersCard", tr("card_mod"),
        tr("card_mod_sub"))
    local row1, rect1 = object("StageRow", modCard)
    group(row1, false, 20, 28, 16).childAlignment = U.TextAnchor.MiddleLeft

    local arenaOpts = {}
    for _, arena in ipairs(ARENAS) do
        arenaOpts[#arenaOpts + 1] = {label = string.format("%s (%s)", arena.name, arena.scene), value = arena.id}
    end
    addDropdown(rect1, tr("arena_label"), 280, 1, arenaOpts, getArena().id, function(v)
        state.stageId = v
    end)

    local buffOpts = {}
    for b = 0, BUFF_MAX do
        buffOpts[#buffOpts + 1] = {label = b == 0 and tr("buff_off") or tr("buff_tier", b), value = b}
    end
    addDropdown(rect1, tr("atk_buff"), 220, 0, buffOpts, state.atkLevel, function(v)
        state.atkLevel = v
    end)
    addDropdown(rect1, tr("hp_buff"), 220, 0, buffOpts, state.hpLevel, function(v)
        state.hpLevel = v
    end)

    local pad1 = object("Pad", modCard)
    layoutElement(pad1, nil, 8)

    -- Card 2: Manual Enemy Override
    local manualCard = addCard(self.Content, "AdvManualCard", tr("card_manual"),
        tr("card_manual_sub"))
    local fieldsRow, fieldsRect = object("FieldsRow", manualCard)
    group(fieldsRow, false, 16, 28, 14).childAlignment = U.TextAnchor.MiddleLeft

    addDropdown(fieldsRect, tr("wave_word"), 145, 0, {
        {label = tr("wave_n", 1), value = 1},
        {label = tr("wave_n", 2), value = 2},
        {label = tr("wave_n", 3), value = 3},
    }, state.form.wave, function(v) state.form.wave = v end)

    inputs.npcId = addInputField(fieldsRect, "NpcId", 200, 0, {
        numeric = true, limit = 10, placeholder = "NpcId", value = state.form.npcId,
        onChange = function(v) state.form.npcId = v end,
    })
    inputs.level = addInputField(fieldsRect, tr("level_label"), 190, 0, {
        numeric = true, limit = 5, placeholder = "100", value = state.form.level,
        onChange = function(v) state.form.level = v end,
    })
    inputs.hp = addInputField(fieldsRect, "HP (1-500M)", 240, 0, {
        numeric = true, limit = 10, placeholder = tostring(DEFAULT_HP), value = state.form.hp,
        onChange = function(v) state.form.hp = v end,
    })

    local countOpts = {}
    for c = 1, MAX_WAVE_ENEMIES do countOpts[#countOpts + 1] = {label = tostring(c), value = c} end
    addDropdown(fieldsRect, tr("count_label"), 140, 0, countOpts, state.form.count, function(v) state.form.count = v end)

    local addBtnRow, addBtnRect = object("AddBtnRow", manualCard)
    group(addBtnRow, false, 16, 28, 12).childAlignment = U.TextAnchor.MiddleLeft
    layoutElement(object("Spacer", addBtnRect), 0, 0, 1)
    actionButton(addBtnRect, tr("add_to_wave"), 220, 62, COLOR_PRIMARY, 25, function()
        local npcId = parseInt(state.form.npcId)
        local lv = parseInt(state.form.level)
        local hp = parseInt(state.form.hp)
        local w = state.form.wave or 1
        local cnt = state.form.count or 1
        if not npcId or npcId < 1 then
            showReply(tr("err_enter_npc"), true)
            return
        end
        if not lv or lv < 1 or lv > MAX_LEVEL then
            showReply(tr("err_level_between", MAX_LEVEL), true)
            return
        end
        if not hp or hp < 1 or hp > MAX_HP then
            showReply(tr("err_hp_between", formatNumber(MAX_HP)), true)
            return
        end
        local currentCount = waveEnemyCount(state.waves[w])
        if currentCount + cnt > MAX_WAVE_ENEMIES then
            showReply(tr("err_wave_has", w, currentCount, MAX_WAVE_ENEMIES), true)
            return
        end
        table.insert(state.waves[w], {npcId = npcId, level = lv, hp = hp, count = cnt})
        showToast(tr("added_x", cnt, resolveNpcName(npcId), w), false)
        self:ShowTab(3)
    end)

    -- Card 3: Raw Share Code & Server Controls
    local liveCode, codeErr = formatShareCode()
    if liveCode and state.importCode == "" then
        state.importCode = liveCode
    end

    local shareCard = addCard(self.Content, "AdvShareCard", tr("card_share"),
        tr("card_share_sub"))

    local editRow, editRect = object("EditCodeRow", shareCard)
    group(editRow, false, 16, 28, 14).childAlignment = U.TextAnchor.MiddleLeft
    local importInput = addInputField(editRect, tr("raw_code"), 560, 1, {
        numeric = false,
        limit = 256,
        placeholder = liveCode or "AF1:30162552:a0:h0:w1=...",
        value = liveCode or state.importCode,
        onChange = function(v) state.importCode = v end,
    })

    local ctrlRow, ctrlRect = object("CtrlRow", shareCard)
    group(ctrlRow, false, 16, 28, 12).childAlignment = U.TextAnchor.MiddleLeft

    actionButton(ctrlRect, tr("copy"), 140, 62, COLOR_DARK, 24, function()
        local code, err = formatShareCode()
        if not code then
            showReply(err, true)
            return
        end
        U.GUIUtility.systemCopyBuffer = code
        state.importCode = code
        state.quickCode = code
        if importInput then importInput.text = code end
        showToast(tr("copied_af"), false)
        addLog(tr("log_copied", code), false)
    end)

    actionButton(ctrlRect, tr("import"), 150, 62, COLOR_PRIMARY, 24, function()
        local raw = importInput and importInput.text or state.importCode
        local parsed, err = parseShareCode(raw)
        if not parsed then
            showReply(err, true)
            return
        end
        state.stageId = parsed.stageId
        state.atkLevel = parsed.atkLevel
        state.hpLevel = parsed.hpLevel
        state.waves = parsed.waves
        local canonical = formatShareCode() or raw
        state.importCode = canonical
        state.quickCode = canonical
        showToast(tr("imported_af"), false)
        addLog(tr("log_imported", canonical), false)
        self:ShowTab(3)
    end)

    actionButton(ctrlRect, tr("check_pb"), 165, 62, COLOR_DARK, 24, function()
        local code = formatShareCode()
        if code then
            sendCommand("arenaforge pb " .. code, showReply)
        else
            sendCommand("arenaforge pb", showReply)
        end
    end)

    actionButton(ctrlRect, tr("disarm"), 150, 62, COLOR_DANGER, 24, function()
        sendCommand("arenaforge clear", function(reply, isErr)
            local failed = isErr or isErrorReply(reply)
            if not failed then
                state.armed = nil
            end
            showReply(reply, failed)
        end)
    end)

    layoutElement(object("Spacer", ctrlRect), 0, 0, 1)

    actionButton(ctrlRect, tr("fight"), 175, 62, COLOR_FIGHT, 26, function()
        launchCurrentEncounter()
    end)

    local pad2 = object("Pad", shareCard)
    layoutElement(pad2, nil, 8)

    -- Card 4: 3-line Server Reply Log
    local logCard = addCard(self.Content, "AdvLogCard", tr("card_log"),
        tr("card_log_sub"))
    local logRow, logRect = object("LogRow", logCard)
    group(logRow, true, 0, 28, 14, 28, 18).childForceExpandWidth = true
    local logBox, logBoxRect = object("LogBox", logRect)
    logBox:AddComponent(typeof(UI.Image)).color = U.Color(0.93, 0.93, 0.94, 1)
    group(logBox, true, 0, 16, 12, 16, 12).childForceExpandWidth = true
    layoutElement(logBox, nil, 108)

    local logText = words(logBoxRect, tr("noreply"), 22, U.Color(0.1, 0.1, 0.1, 1))
    logText.alignment = U.TextAnchor.UpperLeft
    logText.verticalOverflow = U.VerticalWrapMode.Truncate
    self.ReplyLog = logText
    renderLog(self)
end
--endregion

--region Screen Lifecycle
local TAB_BUTTONS = {"BtnVoice", "BtnGraphics", "BtnFight"}
local TAB_TITLES = {tr("tab_quick"), tr("tab_build"), tr("tab_adv")}
local UNUSED = {
    "BtnOther", "BtnDownload", "BtnPush",
    "BtnFpsGame", "BtnDlcHunt", "BtnSpecialTrain", "BtnInstruction",
    "BtnGeneralSkill", "BtnAccount", "BtnInfoTip",
}

function Ui.OnAwake(self)
    XTool.InitUiObject(self)
    state.ui = self
    for _, name in ipairs(UNUSED) do
        if self[name] and not XTool.UObjIsNil(self[name]) then
            self[name].gameObject:SetActiveEx(false)
        end
    end
    if self.BtnDefault and self.BtnDefault.transform and self.BtnDefault.transform.parent then
        self.BtnDefault.transform.parent.gameObject:SetActiveEx(false)
    end
    if self.PanelAsset and self.PanelAsset.gameObject then self.PanelAsset.gameObject:SetActiveEx(false) end
    local stageNameObj = self.Transform:Find("SafeAreaContentPane/SubPanels/TxtStageName")
    if stageNameObj then stageNameObj.gameObject:SetActiveEx(false) end
    self.BtnBack.CallBack = function() self:Close() end
    self.BtnMainUi.CallBack = function() XLuaUiManager.RunMain() end
    self.PanelTabToggles:Init((function()
        local tabs = {}
        for i, name in ipairs(TAB_BUTTONS) do
            tabs[i] = self[name]
            self[name].gameObject:SetActiveEx(true)
            self[name]:SetNameByGroup(0, TAB_TITLES[i])
            local texts = self[name].gameObject:GetComponentsInChildren(typeof(UI.Text), true)
            for t = 0, texts.Length - 1 do
                texts[t].resizeTextForBestFit = true
                texts[t].resizeTextMinSize = 18
                texts[t].resizeTextMaxSize = texts[t].fontSize
            end
        end
        return tabs
    end)(), function(index) self:ShowTab(index) end)
end

function Ui.OnStart(self)
    loadTemplates()
    ensureCatalog()
    local panelUrl = resolvePanelOtherUrl()
    local okLoad, panel = false, nil
    if panelUrl and self.PanelOther then
        okLoad, panel = pcall(function() return self.PanelOther:LoadPrefab(panelUrl) end)
    end
    if okLoad and panel then
        local transform = panel.transform
        local titleNode = transform:Find("Biaoti/TextTitle")
        self.Title = titleNode and titleNode:GetComponent(typeof(UI.Text)) or clone("label", transform):GetComponent(typeof(UI.Text))
        self.Title.horizontalOverflow = U.HorizontalWrapMode.Overflow
        local scrollNode = transform:Find("SView ") or transform:Find("ScrollView")
        self.Scroll = scrollNode and scrollNode:GetComponent(typeof(UI.ScrollRect)) or transform:GetComponentInChildren(typeof(UI.ScrollRect), true)
        self.Content = (scrollNode and scrollNode:Find("Viewport/PanelContent")) or (self.Scroll and self.Scroll.content)
        clearChildren(self.Content)
    else
        local hostRect = self.PanelOther.transform
        local titleGo, titleRect = object("Title", hostRect)
        titleRect.anchorMin, titleRect.anchorMax = U.Vector2(0, 1), U.Vector2(1, 1)
        titleRect.offsetMin, titleRect.offsetMax = U.Vector2(16, -64), U.Vector2(-16, -8)
        self.Title = titleGo:AddComponent(typeof(UI.Text))
        self.Title.font, self.Title.fontSize, self.Title.color = fallbackFont(), 38, U.Color(0.1, 0.1, 0.1, 1)
        self.Title.horizontalOverflow = U.HorizontalWrapMode.Overflow
        local sGo, sRect = object("ScrollView", hostRect)
        sRect.anchorMin, sRect.anchorMax = U.Vector2(0, 0), U.Vector2(1, 1)
        sRect.offsetMin, sRect.offsetMax = U.Vector2(0, 0), U.Vector2(0, -72)
        self.Scroll = sGo:AddComponent(typeof(UI.ScrollRect))
        self.Scroll.horizontal = false
        local vpGo, vpRect = object("Viewport", sRect)
        vpRect.anchorMin, vpRect.anchorMax = U.Vector2(0, 0), U.Vector2(1, 1)
        vpGo:AddComponent(typeof(UI.RectMask2D))
        local cGo, cRect = object("PanelContent", vpRect)
        cRect.anchorMin, cRect.anchorMax = U.Vector2(0, 1), U.Vector2(1, 1)
        cRect.pivot = U.Vector2(0.5, 1)
        cGo:AddComponent(typeof(UI.VerticalLayoutGroup))
        cGo:AddComponent(typeof(UI.ContentSizeFitter))
        self.Scroll.viewport, self.Scroll.content = vpRect, cRect
        self.Content = cRect
    end
    local layout = self.Content:GetComponent(typeof(UI.VerticalLayoutGroup))
    layout.spacing = 28
    layout.padding = U.RectOffset(0, 0, 10, 40)
    layout.childControlWidth, layout.childControlHeight = true, true
    layout.childForceExpandWidth, layout.childForceExpandHeight = true, false
    self.Content:GetComponent(typeof(UI.ContentSizeFitter)).verticalFit = UI.ContentSizeFitter.FitMode.PreferredSize
    self.PanelOther.gameObject:SetActiveEx(true)

    self.PanelTabToggles:SelectIndex(state.activeTab or 1)
end

function Ui.OnDestroy(self)
    if state.ui == self then state.ui = nil end
end

function Ui.ShowTab(self, index)
    state.activeTab = index
    self.Title.text = tr("title") .. "  -  " .. (TAB_TITLES[index] or "")
    self.ReplyLog = nil
    clearChildren(self.Content)
    if index == 1 then
        buildQuickPlayTab(self)
    elseif index == 2 then
        buildComposerTab(self)
    elseif index == 3 then
        buildAdvancedTab(self)
    end
    UI.LayoutRebuilder.ForceRebuildLayoutImmediate(self.Content)
    self.Content.anchoredPosition = U.Vector2.zero
    self:PlayAnimation("AnimQieHuanEnable")
end

-- One class registered once; methods delegate through state.impl so hot reload takes effect immediately.
local function register()
    if not XLuaUiManager.GetUiClass(UI_NAME) then
        local class = XLuaUiManager.Register(XLuaUi, UI_NAME)
        for name in pairs({OnAwake = 1, OnStart = 1, OnDestroy = 1, ShowTab = 1}) do
            class[name] = function(self, ...) return state.impl[name](self, ...) end
        end
    end
    if not state.registered then
        CS.XUiManager.Instance:Register(UI_NAME, CS.XUiType.Normal, CS.XUiResType.Bundle, true, PREFAB_SET, "", "", 0,
            false, false, 0, "")
        state.registered = true
    end
end
--endregion

local function available()
    local player = rawget(_G, "XPlayer")
    if not (player and player.Id) then return false end
    local ok, fighting = pcall(function() return CS.XFight.IsRunning end)
    return not (ok and fighting)
end

function Forge.Open()
    if not available() then return end
    register()
    XLuaUiManager.Open(UI_NAME)
end

function Forge.Toggle()
    if XLuaUiManager.IsUiShow(UI_NAME) then
        XLuaUiManager.Close(UI_NAME)
    else
        Forge.Open()
    end
end

return Forge
