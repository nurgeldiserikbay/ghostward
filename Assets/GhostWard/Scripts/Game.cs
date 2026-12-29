using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;

namespace GhostWard
{
    // Точка входа: лежит на единственном объекте сцены Main и строит всё остальное из кода.
    //
    // Ночь — дожить до рассвета:
    //  1. Осмотр: игрок обводит комнату камерой, игра строит карту темноты (один раз за игру).
    //  2. Ночь: в доме спят несколько сущностей, каждая в своём углу; их будят время, шум, свет, близость.
    //     Приборы — в рюкзаке, каждый чувствует только «своих» по преданию (см. Game.Night.cs).
    //     Проснувшаяся выходит, бродит и уходит спать. Шум выдаёт игрока, тишина и неподвижность прячут.
    //     Изгнать можно только тем, чего она боится. Предметы — жестами:
    //     соль — смахнуть вверх, зеркало — вниз, полынь — зигзаг, фонарь — зажать палец,
    //     железо — двойное касание, колокольчик — встряхнуть.
    //  3. Рассвет: кто был в доме, фото, пополнение запаса; дальше — следующая ночь, их больше.
    // Страх растёт от знаков, близости и нападений; на 100% игра окончена.
    public partial class Game : MonoBehaviour
    {
        enum Phase { Loading, Menu, Scan, Night, Dawn, Over }

        const float NightSeconds = 420f;   // семь минут до рассвета: на часах 00:00 → 06:00
        // Нарастание: с каждой ночью сон беспокойнее — до ночи MaxRampVisit, дальше темп постоянный
        const int MaxRampVisit = 20;
        static float Ramp(int visit) => Mathf.Clamp01((visit - 1) / (float)(MaxRampVisit - 1));
        float sessionTime;   // сколько игрок продержался с начала игры (часы на экране, рекорд)
        const float FearDecay = 2.5f;
        const float EyeHeight = 1.4f;
        float floorY;    // уровень пола, запомненный в начале ночи (в AR телефон может подниматься и опускаться)
        public float Floor => arRig != null ? floorY : cam.transform.position.y - PhoneHeight;
        // высота телефона над полом: в гироскопе — по карте комнаты (пропорция пола и потолка), иначе обычная
        float PhoneHeight => Room != null ? Room.PhoneHeight : gyroRig != null ? Settings.PostureHeight : EyeHeight;

        // Высота середины фигуры: по полу ходят — ступни на полу; летающие парят не ниже 25 см над полом
        // и не упираются в потолок; на потолке — макушкой к потолку.
        public float HoverY(EntityDef def, float centerY)
        {
            var f = Entity.FigureOf(def);
            float floor = Floor, top = floor + CeilingHeight - 0.05f;
            float low = floor + f.Feet + (def.Stance is Stance.Float or Stance.Eye ? 0.25f : 0f);
            float high = top - (f.Size.y - f.Feet);
            return high < low ? low : Mathf.Clamp(centerY, low, high);
        }

        float StanceY(EntityDef def, float floatY)
        {
            var f = Entity.FigureOf(def);
            return def.Stance switch
            {
                Stance.Floor => Floor + f.Feet,
                Stance.Ceiling => Floor + CeilingHeight - (f.Size.y - f.Feet),
                // призраки (фигура человека в полный рост) парят чуть над полом, а не висят на уровне глаз
                Stance.Float when IsDrifter(def) => HoverY(def, Floor + Entity.FigureOf(def).Feet + 0.25f),
                _ => HoverY(def, floatY)
            };
        }

        public static bool IsDrifter(EntityDef def) => Entity.ArchOf(def.Kind) == EntityKind.Ghost;

        // Рядом с прежним местом: чуть ближе к игроку (closer — доля дистанции) и немного вбок, не в стене.
        // Для «моргания» призрака: пропал на миг — и стоит почти там же, но ближе.
        public Vector3 NearbyPosition(EntityDef def, Vector3 from, float closer)
        {
            var camPos = cam.transform.position;
            var flat = from - camPos;
            flat.y = 0f;
            float dist = Mathf.Max(1.3f, flat.magnitude * closer);
            float yaw = Mathf.Atan2(flat.x, flat.z) * Mathf.Rad2Deg + Random.Range(-12f, 12f);
            float limit = RoomLimit(yaw);
            if (limit > 0f) dist = Mathf.Clamp(dist, 1.1f, Mathf.Max(limit, 1.1f));
            var pos = camPos + Quaternion.Euler(0f, yaw, 0f) * Vector3.forward * dist;
            pos.y = StanceY(def, from.y);
            return pos;
        }

        // половина горизонтального угла обзора: в портретной ориентации кадр узкий (~15°)
        float HalfFovX => Mathf.Atan(Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad) * cam.aspect) * Mathf.Rad2Deg;
        const float ScanCoverage = 0.85f;
        // высота потолка: по карте глубины комнаты, если её уже сняли; иначе обычная
        float CeilingHeight => Room != null && Room.CeilingHeight > 0f ? Room.CeilingHeight : 2.6f;
        RoomMap Room => gyroRig != null ? gyroRig.Room : null;
        readonly StepDetector steps = new();
        bool walkHinted;
        float walkCooldown;
        Quaternion lastRoomRot;

        const int RadioAnswerCount = 6;   // ключи radio_1 … radio_6

        Phase phase;
        GameUI ui;
        Camera cam;
        ArRig arRig;
        GyroRig gyroRig;
        MicListener mic;
        AudioSource sfx, drone, heart;
        float heartTimer;

        readonly List<Entity> entities = new();
        readonly DarknessMap map = new();
        Inventory inv;
        int night;
        float nightTime, fear;

        // на кого сейчас «смотрит» режиссёр страха: самая беспокойная из спящих (Focus, каждый кадр)
        EntityDef target;
        Vector3 lair;
        static readonly int GwStyle = Shader.PropertyToID("_GW_Style"), GwAlt = Shader.PropertyToID("_GW_Alt"),
                            GwMode = Shader.PropertyToID("_GW_Mode"), GwLight = Shader.PropertyToID("_GW_Light");
        float roomLight = 0.3f;    // средняя яркость комнаты по осмотру
        bool faintedThisNight;     // первый «полный страх» за ночь — обморок, а не смерть
        float radioCooldown, radioAnswerIn = -1f;
        bool wrongItemUsed;

        // приборы и защита
        Tool tool = Tool.Emf;
        float emf, thermo = 20f, beepTimer, candleTime;
        bool circle, tumar;

        // второй шанс, припасы за рекламу, тайники, пугающие события
        bool revivedThisGame, bonusTaken, overXpGiven;   // второй шанс — один на игру: иначе рекорд времени ничего не значит
        int nightXp;   // опыт за находки этой ночи: тайники, фото

        // модификатор ночи, дело дня, трофеи
        Modifier modifier;
        bool dailyMode, pendingDaily;
        float thunderTimer, thunderMask;

        bool possessedNight, possessionShown, animalShown;

        // подсказки — пока игрок новичок (первые три пережитые ночи)
        bool Beginner => Progress.NightsSurvived < 3 && !prologue;

        // музыка и обучающая первая ночь (пролог)
        Music music;
        bool prologue, nameMusicPlayed;
        int proStep;
        float proTimer, proIdle;
        const int ProSteps = 5;
        GameObject stash;
        float stashTimer, stashGaze, stashLife, stashSound;
        readonly FearDirector director = new();
        int stashesThisNight;
        bool stashHintShown;

        // охота: слух и затаивание
        float quietTime, heardTime;

        // фото сущности
        Texture2D photo;
        bool photoTaking;

        // вид камеры: ночной режим и помехи
        AudioSource staticNoise;
        float nightVision, nightVisionTarget, nextVisionSwitch, glitch;

        // скорость поворота игрока, °/с — по ней ходит двойник и по ней понятно, замер ли игрок
        public float TurnSpeed { get; private set; }
        float TurnSign;   // куда игрок поворачивается: +1 вправо, −1 влево
        // Ходьба в режиме гироскопа — по шагомеру, неточно. Камера при этом «барахлит»: на каждом шаге
        // картинка рвётся и шипит, фигуры мерцают, а каждые 1.5–2.5 м сигнал на миг пропадает. Это и страшно,
        // и прячет неточность: пока экран в помехах, мелкий сдвиг сущности относительно комнаты не виден.
        float walkNoise, walkedSinceLoss, nextSignalLoss = 2f;
        float recaptureUntil;
        Vector3 lastForward;

        // осмотр комнаты
        Vector2[] samplePoints;
        float[] sampleLuma;
        float scanTimer, scanFailTime, scanWait;
        bool ceilingAsked;

        // жесты
        readonly Gestures gestures = new();
        float bellCooldown;

        IEnumerator Start()
        {
            Application.targetFrameRate = 60;
            Know.MigrateOnce();
            Screen.sleepTimeout = SleepTimeout.NeverSleep;
            Screen.orientation = ScreenOrientation.Portrait;

            // «Уши» сцены, пока нет камеры (меню, язык, разрешения): без AudioListener Unity не играет ни звука.
            // Когда появляется камера AR или гироскопа, слушает она (у сущностей объёмный звук), а этот выключается.
            menuEars = gameObject.AddComponent<AudioListener>();
            sfx = gameObject.AddComponent<AudioSource>();
            music = Music.Create(gameObject);
            drone = gameObject.AddComponent<AudioSource>();
            drone.clip = ProceduralAudio.Drone();
            drone.loop = true;
            drone.volume = 0f;
            drone.Play();
            heart = gameObject.AddComponent<AudioSource>();
            heart.clip = ProceduralAudio.Heartbeat();
            staticNoise = gameObject.AddComponent<AudioSource>();
            staticNoise.clip = ProceduralAudio.Static();
            staticNoise.loop = true;
            staticNoise.volume = 0f;
            staticNoise.Play();
            mic = gameObject.AddComponent<MicListener>();

            // сетка точек экрана, по которым меряем яркость при осмотре
            const int gx = 8, gy = 12;
            samplePoints = new Vector2[gx * gy];
            sampleLuma = new float[gx * gy];
            for (int y = 0; y < gy; y++)
                for (int x = 0; x < gx; x++)
                    samplePoints[y * gx + x] = new Vector2((x + 0.5f) / gx, (y + 0.5f) / gy);

            Settings.Apply();
            // бестиарий заполняется только теми, кого игрок распознал сам (Identify); заранее не знаем никого
            Trophies.Unlocked += t => ui.TrophyToast(Loc.F("trophy_got", Trophies.Name(t), Trophies.Reward));
            CreateUI();
            if (Loc.Chosen) ui.ShowMenu();
            else ui.ShowLanguage();
            phase = Phase.Menu;
            yield return AskPermissions();
            // окно согласия на рекламу — после системных запросов камеры и микрофона, не поверх них
            Ads.Init();
        }

        // Камера и микрофон — сразу при запуске, одним запросом, а не посреди ночи.
        IEnumerator AskPermissions()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            var need = new System.Collections.Generic.List<string>();
            if (!UnityEngine.Android.Permission.HasUserAuthorizedPermission(UnityEngine.Android.Permission.Camera))
                need.Add(UnityEngine.Android.Permission.Camera);
            if (!UnityEngine.Android.Permission.HasUserAuthorizedPermission(UnityEngine.Android.Permission.Microphone))
                need.Add(UnityEngine.Android.Permission.Microphone);
            if (need.Count == 0) yield break;
            int answered = 0;
            var cb = new UnityEngine.Android.PermissionCallbacks();
            cb.PermissionGranted += _ => answered++;
            cb.PermissionDenied += _ => answered++;
            cb.PermissionDeniedAndDontAskAgain += _ => answered++;
            UnityEngine.Android.Permission.RequestUserPermissions(need.ToArray(), cb);
            float wait = 60f;
            while (answered < need.Count && wait > 0f) { wait -= Time.unscaledDeltaTime; yield return null; }
#elif UNITY_IOS && !UNITY_EDITOR
            yield return Application.RequestUserAuthorization(UserAuthorization.WebCam | UserAuthorization.Microphone);
#else
            yield break;
#endif
        }

        void CreateUI()
        {
            ui = GameUI.Create();
            ui.PreviewCamera = () => gyroRig != null ? gyroRig.Webcam : null;
            ui.StartPressed += () => { Ads.OnRetry(); StartGame(); };
            ui.PlayPressed += () =>
            {
                pendingDaily = false;
                // первая игра — живой пролог: обучение прямо в ночи, без страниц
                if (Settings.TutorialSeen || !Settings.PrologueDone) StartCoroutine(Play());
                else ui.OpenTutorial(true);
            };
            ui.TutorialFinished += () => StartCoroutine(Play());
            ui.DailyPressed += () =>
            {
                pendingDaily = true;
                if (Settings.TutorialSeen) StartCoroutine(Play());
                else ui.OpenTutorial(true);
            };
            ui.MenuPressed += ToMenu;
            ui.LanguageChosen += lang =>
            {
                bool firstTime = !Loc.Chosen;
                Loc.Set(lang);
                // тексты строятся при сборке интерфейса — проще пересобрать его целиком
                Destroy(ui.gameObject);
                CreateUI();
                if (firstTime) ui.ShowMenu();
                else ui.ShowSettings();
            };
            ui.NextNightPressed += () =>
            {
                // дело дня — одна ночь; после рассвета — в меню
                if (dailyMode) ToMenu();
                else StartNight();
            };
            ui.ToolSelected += t =>
            {
                // ушли с ночной камеры или с тепловизора — вид сразу возвращается, без ожидания случайного эпизода
                if (t != Tool.Night && tool == Tool.Night) nightVisionTarget = 0f;
                if (t != tool) nextVisionSwitch = Mathf.Max(nextVisionSwitch, Random.Range(12f, 20f));
                if (t is Tool.Thermo or Tool.Night) nightVision = t == Tool.Night ? 1f : 0f;   // мгновенно, без растворения
                // прибор достают из рюкзака на ощупь: щелчок, и картинка на миг рвётся, пока он включается
                if (t != tool) glitch = Mathf.Max(glitch, 0.4f);
                tool = t;
                ui.SetTool(t);
                sfx.PlayOneShot(ProceduralAudio.Click(), 0.5f);
            };
            ui.ProtectUsed += UseProtection;
            ui.SecondChancePressed += () => Ads.ShowRewarded(Revive, () => ui.Message(Loc.T("ad_unavailable"), 2f));
            ui.BonusSupplyPressed += () => Ads.ShowRewarded(() =>
            {
                if (bonusTaken) return;
                bonusTaken = true;
                ui.ShowBonus(inv.Bonus());
            }, () => ui.Message(Loc.T("ad_unavailable"), 2f));
            ui.PostureChanged += () => Room?.PostureChanged();   // другая поза — другой масштаб комнаты
            ui.SharePressed += SharePhoto;
            ui.JournalToggled += open =>
            {
                Time.timeScale = open ? 0f : 1f;
                AudioListener.pause = open;
                gestures.Reset();
                ui.CanName = false;   // угадывать по уликам больше не нужно: дневник — справочник знаков
                if (open) ui.ShowJournal(inv);
            };
        }

        // Камера включается только когда игрок нажал «Играть»: AR, если есть, иначе гироскоп.
        IEnumerator Play()
        {
            if (cam == null)
            {
                ui.ShowLoading();
                // последняя строка запуска AR — почему не AR (выключен, нет сервисов, не поддерживается)
                yield return ArRig.TryCreate(r => arRig = r, msg => { arReason = msg; ui.SetDiagnostics(msg); });
                if (arRig != null)
                {
                    cam = arRig.Cam;
                    // если за 8 секунд с камеры AR не пришло ни одного кадра — уходим в режим гироскопа
                    float wait = 8f;
                    while (wait > 0f && !arRig.ReceivingFrames)
                    {
                        wait -= Time.unscaledDeltaTime;
                        ui.SetDiagnostics(arRig.Diagnostics());
                        yield return null;
                    }
                    if (!arRig.ReceivingFrames)
                    {
                        arReason = "AR: камера AR не дала кадров за 8 с";
                        arRig.Shutdown();
                        arRig = null;
                    }
                }
                if (arRig == null)
                {
                    gyroRig = GyroRig.Create();
                    cam = gyroRig.Cam;
                }
            }
            dailyMode = pendingDaily;
            StartGame();
            ui.Message(Loc.T(arRig != null ? "mode_ar" : "mode_gyro"), 3f);
        }

        void ToMenu()
        {
            ui.SetInstruction("", 0, 0);
            dailyMode = false;
            DestroyStash();
            ClearEntities();
            phase = Phase.Menu;
            ui.SetHidden(false);
            ui.ShowMenu();
        }

        // ---------- ход игры ----------

        void StartGame()
        {
            inv = Inventory.Starting();
            night = 0;
            fear = 0f;
            sessionTime = 0f;
            revivedThisGame = false;
            ui.SetHudBonus(false);
            circle = tumar = false;
            candleTime = 0f;
            prologue = !Settings.PrologueDone && !dailyMode;
            // комнату осматриваем один раз за игру: дальше ночи идут в той же комнате
            map.Clear();
            Room?.Clear();
            StartNight();
        }

        AudioListener menuEars;

        void Update()
        {
            if (menuEars != null) menuEars.enabled = cam == null;
            sfx.volume = Settings.Sfx;
            if (TestMode.On && ui.DepthViewOn && cam != null)
            {
                // для наложения глубины: луч каждого пикселя экрана
                Shader.SetGlobalMatrix("_GW_InvViewProj", (cam.projectionMatrix * cam.worldToCameraMatrix).inverse);
                Shader.SetGlobalVector("_GW_CamPos", cam.transform.position);
            }
            if (TestMode.On)
            {
                ui.SetDiagnostics(DiagnosticsText());
                ui.SetPhoneHeight(PhoneHeightText());
            }
            UpdateRoom();
            if (ui.JournalOpen) return;

            if (cam != null) ui.SetMapStrip(map, cam.transform.forward, phase == Phase.Scan);
            if (phase == Phase.Scan) { music.SetScan(); UpdateScan(); UpdateLook(Time.deltaTime); return; }   // приборы видны и во время осмотра
            if (phase != Phase.Night)
            {
                if (phase == Phase.Over) music.SetSilence();
                else music.SetMenu();
                drone.volume = Mathf.MoveTowards(drone.volume, 0.15f * Settings.Ambience, Time.deltaTime);
                staticNoise.volume = 0f;
                UpdateLook(Time.deltaTime);
                return;
            }

            float dt = Time.deltaTime;
            entities.RemoveAll(e => e == null);

            var fwd = cam.transform.forward;
            TurnSpeed = Mathf.Lerp(TurnSpeed, Vector3.Angle(fwd, lastForward) / Mathf.Max(dt, 1e-3f), dt * 8f);
            float turnNow = Vector3.Cross(lastForward, fwd).y;
            if (Mathf.Abs(turnNow) > 1e-4f) TurnSign = Mathf.Lerp(TurnSign, Mathf.Sign(turnNow), dt * 6f);
            lastForward = fwd;

            if (!prologue) nightTime += dt;
            sessionTime += dt;
            // часы ночи: 00:00 → 06:00 (минуты на экране — часы ночи, секунды — минуты)
            ui.SetClock(nightTime / NightSeconds * 360f);
            if (nightTime >= NightSeconds) { Dawn(); return; }

            UpdateNight(dt);
            if (phase != Phase.Night) return;
            UpdateMusic();
            UpdateProtection(dt);
            UpdateStash(dt);
            UpdateScares(dt);

            UpdateFear(dt);
            UpdateAtmosphere(dt);
            UpdateLook(dt);
            ui.SetMic(mic.Available ? mic.Level : -1f, AnyAwake());
            ui.UpdateCues(cam, entities);
        }

        // ---------- музыка ----------

        void UpdateMusic()
        {
            float near = 0f;
            foreach (var e in entities)
                if (e != null && e.Alive && e.Current != Entity.State.Lurking)
                    near = Mathf.Max(near, Mathf.Clamp01(1f - (e.FlatDistance() - 0.8f) / 3f));
            // кто-то ходит — музыка охоты; все спят — тревога по самой беспокойной
            float unrest = 0f;
            foreach (var p in presences) if (!p.Gone && !p.Awake) unrest = Mathf.Max(unrest, p.Unrest);
            if (AnyAwake()) music.SetHunt(near, fear / 100f);
            else music.SetInvestigation(unrest, fear / 100f);
        }

        float AngleTo(Vector3 pos) => Vector3.Angle(cam.transform.forward, pos - cam.transform.position);

        float YawTo(Vector3 pos)
        {
            var to = pos - cam.transform.position;
            return Mathf.Atan2(to.x, to.z) * Mathf.Rad2Deg;
        }

        // где логово относительно взгляда: впереди, слева, справа, за спиной, сверху, снизу
        string Direction(Vector3 pos)
        {
            var to = pos - cam.transform.position;
            float pitch = Mathf.Asin(Mathf.Clamp(to.normalized.y, -1f, 1f)) * Mathf.Rad2Deg;
            if (pitch > 25f) return Loc.T("dir_up");
            if (pitch < -25f) return Loc.T("dir_down");
            var fwd = cam.transform.forward;
            float d = Mathf.DeltaAngle(Mathf.Atan2(fwd.x, fwd.z) * Mathf.Rad2Deg, Mathf.Atan2(to.x, to.z) * Mathf.Rad2Deg);
            if (Mathf.Abs(d) < 45f) return Loc.T("dir_front");
            if (Mathf.Abs(d) > 135f) return Loc.T("dir_back");
            return Loc.T(d > 0f ? "dir_right" : "dir_left");
        }

        // тепловизор видит живых: животное подсказывает, где логово; «одержимый» человек — холодный
        void UpdateThermalLife()
        {
            if (gyroRig == null || tool != Tool.Thermo) return;
            if (gyroRig.AnimalInView && !animalShown)
            {
                animalShown = true;
                ui.Narrate(Loc.F("n.Animal", Direction(lair)));
            }
            if (possessedNight && gyroRig.PersonInView && !possessionShown)
            {
                possessionShown = true;
                music.Play(Music.Stinger.Strings, 0.35f);
                ui.Narrate(Loc.T("n.Possessed"));
                sfx.PlayOneShot(ProceduralAudio.Whisper(), 0.6f * Settings.Sfx);
                AddFear(5f);
            }
        }

        // ---------- защита ----------

        void UseProtection(Protect p)
        {
            if (phase != Phase.Night) return;
            bool active = p switch { Protect.Circle => circle, Protect.Candle => candleTime > 0f, Protect.Tumar => tumar, _ => false };
            if (active) { ui.Message(Loc.T("already"), 1.5f); return; }
            if (!inv.Use(p)) { Empty(Loc.F("no_more", Loc.T($"p.{p}.name"))); return; }

            switch (p)
            {
                case Protect.Circle:
                    circle = true;
                    ui.SaltBurst();
                    sfx.PlayOneShot(ProceduralAudio.SaltThrow(), 1f);
                    ui.Message(Loc.T("circle_set"), 2f);
                    break;
                case Protect.Candle:
                    candleTime = 60f;
                    sfx.PlayOneShot(ProceduralAudio.Click(), 0.6f);
                    ui.Message(Loc.T("candle_lit"), 2f);
                    break;
                case Protect.Tumar:
                    tumar = true;
                    sfx.PlayOneShot(ProceduralAudio.BellRing(), 0.3f);
                    ui.Message(Loc.T("tumar_on"), 2f);
                    break;
                case Protect.Calm:
                    fear = Mathf.Max(0f, fear - 40f);
                    ui.Message(Loc.T("calm_used"), 2f);
                    break;
            }
            ui.SetProtection(inv);
            ui.CloseBag();
        }

        void SharePhoto()
        {
            if (photo == null) return;
            if (!PhotoShare.Share(photo, Loc.F("share_text", GameUI.Clock(sessionTime)))) ui.Message(Loc.T("share_fail"), 2f);
        }

        // ---------- камера и атмосфера ----------

        // Камера: тёмная, иногда переключается в ночной режим; рядом с сущностью и у логова — помехи.
        void UpdateLook(float dt)
        {
            if (phase == Phase.Night)
            {
                // сами по себе эпизоды ночного видения — только когда прибор камеру не занимает (ЭМП, радио);
                // иначе они перекрывали тепловизор и не давали выключить ночную камеру
                bool deviceView = tool is Tool.Thermo or Tool.Night;
                if (!deviceView) nextVisionSwitch -= dt;
                if (!deviceView && nextVisionSwitch <= 0f)
                {
                    bool on = nightVisionTarget < 0.5f;
                    nightVisionTarget = on ? 1f : 0f;
                    nextVisionSwitch = on ? Random.Range(10f, 16f) : Random.Range(18f, 32f);
                    sfx.PlayOneShot(ProceduralAudio.Click(), 0.8f);
                    glitch = Mathf.Max(glitch, 0.35f);
                }

                float near = 0f;
                foreach (var e in entities)
                    if (e.Alive && e.Current != Entity.State.Lurking)
                        near = Mathf.Max(near, Mathf.Clamp01(1f - (e.FlatDistance() - 0.8f) / 2.2f));
                glitch = Mathf.Max(Mathf.MoveTowards(glitch, 0f, dt * 2f), near * 0.35f);
                // идёт — помехи не гаснут до конца
                walkNoise = Mathf.MoveTowards(walkNoise, 0f, dt * 0.7f);
                glitch = Mathf.Max(glitch, walkNoise * 0.2f);
            }
            else
            {
                nightVisionTarget = 0f;
                glitch = Mathf.MoveTowards(glitch, 0f, dt * 2f);
            }

            // ночная камера держит ночное видение, пока выбрана; тепловизор — без примесей
            if (tool == Tool.Night && phase is Phase.Scan or Phase.Night) nightVisionTarget = 1f;
            else if (tool == Tool.Thermo) nightVisionTarget = 0f;

            // переключение режимов не плавное, а через короткий «сбой»
            nightVision = Mathf.MoveTowards(nightVision, nightVisionTarget, dt * 6f);
            staticNoise.volume = Mathf.Max(glitch * 0.35f * Settings.Ambience, Mathf.MoveTowards(staticNoise.volume, 0f, dt * 0.5f));
            // эпизоды ночного режима: зелёное ночное видение, а если оно уже выбрано — ИК-камера
            bool thermal = tool == Tool.Thermo && phase is Phase.Scan or Phase.Night;
            var style = thermal ? Vision.Thermal : Settings.Vision;
            var episode = Settings.Vision == Vision.NightGreen ? Vision.NightShot : Vision.NightGreen;   // светлее, но в той же зелёной гамме
            // в ночь одержимости нейросеть ищет людей и в обычном виде камеры
            bool watchPeople = possessedNight && phase == Phase.Night;
            if (gyroRig != null)
            {
                gyroRig.SetThermalSeg(thermal || watchPeople, possessedNight);
                gyroRig.SetPossession(possession, watchPeople && (gyroRig.PersonInView || possession > 0f));
                gyroRig.SetLook(style, episode, nightVision, glitch);
            }
            // сущности «снимаются» той же камерой: тот же вид и свет комнаты
            Shader.SetGlobalFloat(GwStyle, (int)style);
            Shader.SetGlobalFloat(GwAlt, (int)episode);
            Shader.SetGlobalFloat(GwMode, nightVision);
            Shader.SetGlobalFloat(GwLight, roomLight);
            float baseGrain = style switch { Vision.Normal => 0f, Vision.Dark => 0.05f, _ => 0.06f };
            ui.DarkBase = style switch { Vision.Normal => 0.15f, Vision.Dark => 0.55f, Vision.Thermal => 0.2f, _ => 0.38f }
                          + (modifier == Modifier.NewMoon && phase == Phase.Night ? 0.15f : 0f);
            ui.SetGrain(baseGrain + nightVision * 0.08f + glitch * 0.25f);
            if (inv != null) ui.SetBattery(inv.Battery);
        }

        // высота телефона и глубина: сколько кадров глубины сошлось и расстояние до того, что в прицеле
        string arReason = "";

        string PhoneHeightText()
        {
            if (cam == null) return "";
            return ModeLine() + "\n" + PhoneLine() + "\n" + DepthLine();
        }

        // какой режим сейчас работает: AR (ARCore следит за положением телефона) или гироскоп (только поворот)
        string ModeLine() => arRig != null
            ? "РЕЖИМ: AR (ARCore)"
            : "РЕЖИМ: ГИРОСКОП" + (arReason != "" ? " — " + arReason.Replace("AR недоступен: ", "").Replace("AR: ", "") : "");

        string DepthLine()
        {
            if (arRig != null)
            {
                float d = arRig.CenterDistance();
                return $"Глубина ARCore: {arRig.DepthMode}\nВ прицеле: " + (d > 0f ? $"{d:0.00} м" : "— (не нашёл)");
            }
            var room = Room;
            if (room == null || !room.Available) return "Глубина: выключена (графика «экономная»)";
            if (!room.Has) return $"Глубина: кадров нет, последний — {room.LastFrame}\nВ прицеле: —";
            var f = cam.transform.forward;
            float yaw = Mathf.Atan2(f.x, f.z) * Mathf.Rad2Deg, pitch = Mathf.Asin(Mathf.Clamp(f.y, -1f, 1f)) * Mathf.Rad2Deg;
            float r = room.Range(yaw, pitch);
            return $"Глубина: кадров {room.Frames}, последний — {room.LastFrame}\nВ прицеле: " +
                   (r > 0f ? $"{r:0.00} м" : "— (сюда ещё не смотрели)");
        }

        string PhoneLine()
        {
            if (arRig != null)
                return arRig.TryFloor(out float planeY)
                    ? $"Телефон: {cam.transform.position.y - planeY:0.00} м над полом\nпо полу ARCore"
                    : $"Телефон: ~{EyeHeight:0.00} м\nAR ещё не нашёл пол";
            var room = Room;
            if (room == null || !room.Available) return $"Телефон: {PhoneHeight:0.00} м\nпо позе, карта глубины выключена";
            return room.HeightMeasured
                ? $"Телефон: {room.PhoneHeight:0.00} м над полом\nпо потолку, потолок {room.CeilingHeight:0.0} м"
                : $"Телефон: {room.PhoneHeight:0.00} м (по позе)\nпосмотри на потолок, чтобы измерить";
        }

        string DiagnosticsText()
        {
            string rig = arRig != null ? arRig.Diagnostics() : gyroRig != null ? gyroRig.Diagnostics() : "старт…";
            string micState = mic == null ? "" : mic.Available ? $"\nмикрофон {mic.Level:0.00}" : mic.Denied ? "\nмикрофон запрещён" : "";
            string room = Room != null ? $"\nглубина: {Room.Status}" + (Room.CeilingHeight > 0f ? $", потолок {Room.CeilingHeight:0.0} м" : "") + (Room.LastSpot != "" ? $"\nместо: {Room.LastSpot}" : "") : "";
            // кто спит в доме, где и насколько беспокойно — чтобы проверять приборы и защиту
            string who = "";
            if (phase == Phase.Night)
            {
                foreach (var p in presences)
                {
                    var flat = p.Home - cam.transform.position;
                    flat.y = 0f;
                    who += $"\n{p.Def.Name}: {(p.Gone ? "изгнана" : p.Awake ? "ходит" : $"спит {p.Unrest * 100f:0}%")}, {Direction(p.Home)}, {flat.magnitude:0.0} м" +
                           $"; {string.Join("/", System.Array.ConvertAll(p.Def.Clues, c => c.ToString()))}; изгнать: {p.Def.Bane}";
                }
                who += $"\nстрах {fear:0}, до рассвета {NightSeconds - nightTime:0} с";
            }
            return (map.Empty ? rig : $"{rig}\nкарта {Mathf.RoundToInt(map.Coverage * 100)}%") + room + micState + who;
        }

        // Режим гироскопа: карта глубины снимается, пока идёт ночь (в осмотре — часто, потом — изредка, чтобы
        // поправлять дрейф), и следим за шагами: телефон не знает, что игрок перешёл, и всё «поехало бы» вместе с ним.
        void UpdateRoom()
        {
            // AR: пол уточняется, когда ARCore находит плоскость пола
            if (arRig != null && phase == Phase.Night && arRig.TryFloor(out float planeY))
                floorY = planeY;
            var room = Room;
            if (room == null) return;
            bool active = phase is Phase.Scan or Phase.Night;
            room.Capturing = active && !ui.JournalOpen;
            // после перехода карта снимается заново — чаще, пока не наберётся
            room.Interval = phase == Phase.Scan || Time.time < recaptureUntil ? 0.3f : 2.5f;

            float dt = Time.deltaTime;
            float turn = Quaternion.Angle(cam.transform.rotation, lastRoomRot) / Mathf.Max(dt, 1e-3f);
            lastRoomRot = cam.transform.rotation;
            walkCooldown -= dt;
            // жесты предметов и резкие повороты тоже трясут телефон — тогда шаги не считаем
            bool suppress = !active || ui.JournalOpen || gestures.Pressing || turn > 90f;
            int stepped = steps.Tick(dt, Time.time, suppress);
            if (stepped > 0) OnSteps(stepped);
        }

        void WalkGlitch(float meters)
        {
            walkNoise = 1f;
            glitch = Mathf.Max(glitch, 0.75f);
            if (wanderer != null) wanderer.Flicker(0.35f);
            foreach (var e in entities)
                if (e != null && e.Alive) e.Flicker(Random.Range(0.25f, 0.45f));

            walkedSinceLoss += meters;
            if (walkedSinceLoss < nextSignalLoss) return;
            walkedSinceLoss = 0f;
            nextSignalLoss = Random.Range(1.5f, 2.5f);
            StartCoroutine(SignalLoss());
        }

        // сигнал пропал на миг: чёрный кадр, треск, щелчок — и картинка возвращается в помехах
        IEnumerator SignalLoss()
        {
            glitch = 1f;
            sfx.PlayOneShot(ProceduralAudio.Click(), 0.7f);
            sfx.PlayOneShot(ProceduralAudio.Static(), 0.35f * Settings.Ambience);
            ui.Flash(new Color(0f, 0f, 0f, 0.96f));
            foreach (var e in entities)
                if (e != null && e.Alive) e.Flicker(0.6f);
            yield return new WaitForSeconds(Random.Range(0.18f, 0.35f));
            sfx.PlayOneShot(ProceduralAudio.Click(), 0.5f);
            ui.Flash(new Color(0f, 0f, 0f, 0.7f));
            glitch = 1f;
        }

        // темнота комнаты по азимуту (карта осмотра) 0..1; -1 — не знаем
        float DarknessAt(float yaw)
        {
            int c = Mathf.Clamp(Mathf.FloorToInt((Mathf.DeltaAngle(0f, yaw) + 180f) / (360f / DarknessMap.YawCells)), 0, DarknessMap.YawCells - 1);
            return map.ColumnDarkness(c);
        }

        // сколько места по азимуту до стены или шкафа (м по горизонтали); -1 — не знаем
        // в AR неизвестное направление считаем тесным (2.5 м): иначе сущность вставала на 4 м — в стене или за ней,
        // и карта глубины прятала её целиком
        const float ArUnknownLimit = 2.5f;
        float RoomLimit(float yaw) => RoomLimit(yaw, out _);
        float RoomLimit(float yaw, out bool known)
        {
            known = true;
            if (arRig != null)
            {
                float l = arRig.MaxDistance(cam.transform.position, Quaternion.Euler(0f, yaw, 0f) * Vector3.forward);
                if (l >= 0f) return l;
                known = false;
                return ArUnknownLimit;
            }
            var room = Room;
            return room != null && room.Has ? room.MaxDistance(yaw) : -1f;
        }

        // Игрок идёт (режим гироскопа): каждый шаг — ~0.6 м туда, куда смотрит камера. Сущности, логово, холодное
        // пятно остаются на своих местах в комнате: подошёл — они ближе и крупнее, отошёл — дальше.
        // Карта глубины снята с прежнего места — отошёл больше чем на 0.6 м, снимаем её заново.
        // Во время осмотра комнаты ходить не стоит (карта темноты — по направлениям от одной точки) — подсказка.
        void OnSteps(int count)
        {
            if (gyroRig == null) return;
            if (phase == Phase.Scan)
            {
                if (!walkHinted) { walkHinted = true; ui.Hint(Loc.T("h.StandStill")); }
                return;
            }
            var fwd = cam.transform.forward;
            fwd.y = 0f;
            if (fwd.sqrMagnitude < 1e-3f) return;   // телефон смотрит в пол или в потолок — куда шагнул, не понять
            float stride = 0.6f * Mathf.Clamp(PhoneHeight / EyeHeight, 0.8f, 1.15f);
            gyroRig.Walk(fwd.normalized * stride * count);
            WalkGlitch(stride * count);

            var room = Room;
            if (room != null && room.Has)
            {
                var moved = cam.transform.position - room.Origin;
                moved.y = 0f;
                if (moved.magnitude + stride * count > 0.6f)
                {
                    room.Clear(keepHeight: true);   // держит телефон так же — высоту не теряем
                    recaptureUntil = Time.time + 6f;
                }
            }
        }

        void UpdateScan()
        {
            drone.volume = Mathf.MoveTowards(drone.volume, 0.25f * Settings.Ambience, Time.deltaTime * 0.3f);
            scanTimer -= Time.deltaTime;
            if (scanTimer > 0f) return;
            scanTimer = 0.15f;

            bool sampled = arRig != null ? arRig.SampleLuma(samplePoints, sampleLuma) : gyroRig.SampleLuma(samplePoints, sampleLuma);
            if (!sampled)
            {
                // камеры нет — играем без карты, логово выбирается случайно
                scanFailTime += 0.15f;
                if (scanFailTime > 4f) BeginNight();
                return;
            }

            float mean = 0f;
            int n = 0;
            foreach (var l in sampleLuma) if (l >= 0f) { mean += l; n++; }
            if (n == 0) return;
            mean = Mathf.Max(mean / n, 0.02f);
            roomLight = Mathf.Lerp(roomLight, mean, 0.2f);

            for (int i = 0; i < samplePoints.Length; i++)
            {
                if (sampleLuma[i] < 0f) continue;
                var dir = cam.ViewportPointToRay(samplePoints[i]).direction;
                map.Add(dir, sampleLuma[i] / mean);
            }

            ui.SetScan(map.Coverage / ScanCoverage);
            if (map.Coverage < ScanCoverage) return;
            // комната обведена; карте глубины ещё нужен потолок — по нему узнаём высоту телефона и рост фигур.
            // Ждём не дольше 20 с, и только если карта глубины вообще работает
            scanWait += 0.15f;
            var room = Room;
            bool needCeiling = room != null && room.Available && room.Has && !room.HeightMeasured && scanWait < 20f;
            if (needCeiling)
            {
                if (!ceilingAsked) { ceilingAsked = true; ui.Message(Loc.T("scan_ceiling"), 4f); }
                return;
            }
            BeginNight();
        }

        // Место для сущности: сектор карты по привычке её логова, не ближе minAngle к взгляду игрока.
        // Расстояние: если место ниже горизонта — это пол, считаем по наклону и высоте глаз;
        // иначе это проём или дальняя стена — 3–4.5 м. maxDist > 0 ограничивает дальность.
        public Vector3 PickPosition(EntityDef def, float minAngle, float maxDist) => PickPosition(def, minAngle, maxDist, 180f);

        // последнее место пугающего появления (PickPosition с staging): выглядывание, голова над мебелью или обычное
        RoomMap.Spot stagedSpot;

        // maxAngle — место не дальше этого угла от взгляда; staging — для пугающего появления
        // (можно выглянуть из-за края шкафа или показать только голову над диваном)
        public Vector3 PickPosition(EntityDef def, float minAngle, float maxDist, float maxAngle, bool staging = false)
        {
            stagedSpot = default;
            var camPos = cam.transform.position;
            var fwd = cam.transform.forward;
            fwd.y = 0f;
            if (fwd.sqrMagnitude < 1e-3f) fwd = Vector3.forward;
            fwd.Normalize();

            // Режим гироскопа с картой комнаты: осмысленное место по повадке — проём, угол, за мебелью (RoomMap.TryPickSpot).
            // Иначе (AR, карта не снята): сектор карты темноты, место без стены или шкафа вплотную;
            // упёрлись — ищем другое (до шести попыток), иначе ставим как получилось
            var room = Room;
            float yaw = 0f, pitch = 0f, dist = 0f;
            float viewYawDeg = Mathf.Atan2(fwd.x, fwd.z) * Mathf.Rad2Deg;
            RoomMap.Spot spot = default;
            bool spotted = arRig == null && room != null
                           && room.TryPickSpot(viewYawDeg, minAngle, maxDist, def.Lair, DarknessAt, out spot, maxAngle, staging);
            if (spotted)
            {
                if (staging) stagedSpot = spot;
                yaw = spot.Yaw;
                dist = spot.Dist;
                pitch = def.Lair == Lair.Ceiling ? 30f : 0f;
            }
            for (int attempt = 0; attempt < 6 && !spotted; attempt++)
            {
                if (!map.TryPick(fwd, minAngle, def.Lair, out yaw, out pitch))
                {
                    float viewYaw = Mathf.Atan2(fwd.x, fwd.z) * Mathf.Rad2Deg;
                    yaw = viewYaw + Random.Range(minAngle, 180f) * (Random.value < 0.5f ? -1f : 1f);
                    pitch = def.Lair switch { Lair.Floor => -25f, Lair.Ceiling => 30f, _ => 0f };
                }

                if (def.Lair == Lair.Near) dist = Random.Range(1.4f, 2.2f);
                else if (def.Lair == Lair.Far) dist = Random.Range(3.8f, 4.8f);
                else if (pitch < -8f) dist = Mathf.Clamp(PhoneHeight / Mathf.Tan(-pitch * Mathf.Deg2Rad), 2.2f, 4.5f);
                else dist = Random.Range(3.2f, 4.5f);
                if (maxDist > 0f) dist = Mathf.Min(dist, maxDist);

                float limit = RoomLimit(yaw, out bool known);
                if (!known && arRig != null && attempt < 4) continue;   // AR: сначала ищем место там, где стены уже видели
                if (limit < 0f) break;                              // туда ещё не смотрели — как без карты
                if (limit < 1.3f && attempt < 5) continue;          // стена или шкаф в шаге — тесно
                // ползающим по полу — на видимый пол, чтобы фигура не «висела» над столом
                if (def.Lair == Lair.Floor && room != null)
                {
                    float reach = room.FloorReach(yaw);
                    if (reach > 1.4f) dist = Mathf.Min(dist, reach);
                }
                dist = Mathf.Clamp(dist, 1.1f, Mathf.Max(limit, 1.1f));
                break;
            }

            var dir = Quaternion.Euler(0f, yaw, 0f) * Vector3.forward;
            var pos = camPos + dir * dist;
            pos.y = StanceY(def, def.Stance == Stance.Float
                ? camPos.y + Mathf.Clamp(Mathf.Tan(pitch * Mathf.Deg2Rad) * dist, -0.4f, 0.8f)
                : camPos.y);
            if (stagedSpot.Kind == RoomMap.SpotKind.OverFurniture)
            {
                // над краем мебели видна только голова: где проходит луч взгляда через верх мебели на расстоянии фигуры
                var f = Entity.FigureOf(def);
                float eye = camPos.y - Floor;
                float hidden = eye - (eye - stagedSpot.CoverTop) * (dist / Mathf.Max(stagedSpot.CoverDist, 0.5f));
                float topY = Floor + Mathf.Max(hidden, 0.3f) + 0.4f;   // 40 см над краем — голова и плечи
                pos.y = Mathf.Min(pos.y, topY - (f.Size.y - f.Feet));
            }
            return pos;
        }

        // куда уйти из пугающего места, когда на неё посмотрели: за край шкафа или вниз за мебель
        Vector3 HideDirection(Vector3 pos)
        {
            switch (stagedSpot.Kind)
            {
                case RoomMap.SpotKind.Peek:
                    var to = pos - cam.transform.position;
                    to.y = 0f;
                    float yaw = Mathf.Atan2(to.x, to.z) * Mathf.Rad2Deg;
                    return Quaternion.Euler(0f, yaw - stagedSpot.Side * 90f, 0f) * Vector3.forward;   // к закрытой стороне
                case RoomMap.SpotKind.OverFurniture:
                    return Vector3.down;
                default:
                    return Vector3.zero;
            }
        }


        static string JoinLines(string a, string b) =>
            string.IsNullOrEmpty(a) ? b : string.IsNullOrEmpty(b) ? a : a + "\n" + b;

        // «Второй шанс» за наградную рекламу: игрок приходит в себя, сущность отступает. Раз за ночь.
        void Revive()
        {
            if (phase != Phase.Over || revivedThisGame) return;
            revivedThisGame = true;
            phase = Phase.Night;
            fear = 45f;
            foreach (var e in entities)
            {
                if (e == null) continue;
                e.gameObject.SetActive(true);
                e.Repel();
            }
            ui.ShowHud();
            ui.Message(Loc.T("revived"), 3f);
        }

        void PlayAt(AudioClip clip, Vector3 pos, float volume) =>
            AudioSource.PlayClipAtPoint(clip, pos, volume * Settings.Sfx);

        // ---------- тайники ----------

        // Иногда в тёмном месте комнаты появляется блик: посмотри на него секунду — и найдёшь припасы.
        void UpdateStash(float dt)
        {
            if (stash == null)
            {
                if (phase != Phase.Night || prologue || stashesThisNight >= (modifier == Modifier.NewMoon ? 3 : 2)) return;
                stashTimer -= dt;
                if (stashTimer > 0f) return;
                SpawnStash();
                return;
            }

            stashLife -= dt;
            if (stashLife <= 0f) { DestroyStash(); return; }

            var to = stash.transform.position - cam.transform.position;
            float angle = Vector3.Angle(cam.transform.forward, to);
            stashGaze = angle < 9f ? stashGaze + dt : Mathf.Max(0f, stashGaze - dt * 0.5f);
            float pulse = 0.12f + 0.05f * Mathf.Sin(Time.time * 6f) + stashGaze * 0.12f;
            stash.transform.localScale = Vector3.one * pulse;
            stash.transform.rotation = Quaternion.LookRotation(to, Vector3.up);

            stashSound -= dt;
            if (stashSound <= 0f)
            {
                stashSound = 4f;
                PlayAt(ProceduralAudio.Shimmer(), stash.transform.position, 0.25f);
            }

            if (stashGaze >= 1f)
            {
                string what = inv.Stash();
                nightXp += 25;
                Trophies.OnStash();
                sfx.PlayOneShot(ProceduralAudio.BellRing(), 0.3f);
                ui.Message(Loc.F("found_item", what), 2f);
                ui.SetProtection(inv);
                DestroyStash();
            }
        }

        void SpawnStash()
        {
            stashesThisNight++;
            stashTimer = Random.Range(45f, 70f);
            stashLife = 30f;
            stashGaze = 0f;
            stashSound = 0f;

            // место — тёмный угол на карте, на высоте мебели
            var pos = PickPosition(Catalog.Get(EntityKind.Shade), 50f, 3f);
            pos.y = Floor + Random.Range(0.3f, 1.1f);
            stash = GameObject.CreatePrimitive(PrimitiveType.Quad);
            stash.name = "Stash";
            Destroy(stash.GetComponent<Collider>());
            stash.transform.position = pos;
            var mr = stash.GetComponent<MeshRenderer>();
            mr.sharedMaterial = new Material(Shader.Find("GhostWard/Spark"));
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            var mf = stash.GetComponent<MeshFilter>();
            var colors = new Color[mf.mesh.vertexCount];
            for (int i = 0; i < colors.Length; i++) colors[i] = new Color(1f, 0.8f, 0.45f, 1f);
            mf.mesh.colors = colors;

            if (!stashHintShown)
            {
                stashHintShown = true;
                ui.Message(Loc.T("stash_hint"), 4f);
            }
        }

        void DestroyStash()
        {
            if (stash == null) return;
            Destroy(stash.GetComponent<MeshRenderer>().sharedMaterial);
            Destroy(stash);
            stash = null;
        }

        // ---------- пугающие события ----------

        // Время от времени: шаги за спиной, хлопок двери, дыхание у самого уха, мигание света, шёпот.
        void UpdateScares(float dt)
        {
            thunderMask -= dt;
            if (modifier == Modifier.Storm)
            {
                thunderTimer -= dt;
                if (thunderTimer <= 0f)
                {
                    thunderTimer = Random.Range(15f, 28f);
                    thunderMask = 3f;
                    ui.Flash(new Color(0.9f, 0.92f, 1f, 0.85f));
                    ui.Shake(0.4f);
                    var dir = Quaternion.Euler(0f, Random.Range(0f, 360f), 0f) * Vector3.forward;
                    PlayAt(ProceduralAudio.Crash(), cam.transform.position + dir * 6f, 0.9f);
                    PlayAt(ProceduralAudio.Drone(), cam.transform.position + dir * 6f, 0.6f);
                }
            }
            if (prologue) return;

            // волны страха ведёт режиссёр: тишина → нарастание → развязка → передышка
            var focus = Focus();
            if (focus == null) return;   // все изгнаны — до рассвета тихо
            float tension = Mathf.Max(fear / 100f, focus.Unrest);
            var beat = director.Tick(dt, tension, Ramp(night), !focus.Awake, focus.Awake ? 1f : focus.Unrest);
            // «Мёртвая тишина»: ни звука, но фигура в кадре остаётся
            if (modifier == Modifier.Silence && beat != Beat.Presence) return;
            switch (beat)
            {
                case Beat.Murmur: PlayMurmur(); break;
                case Beat.FalseAlarm: PlayFalseAlarm(); break;
                case Beat.Strike: SignatureScare(); break;
                case Beat.Presence:
                    if (target.Invisible) { if (modifier != Modifier.Silence) SignatureScare(); }
                    // спокойная — только проходит вдалеке; потревоженная чаще «стоит и смотрит» из-за края или над мебелью
                    else if (focus.Unrest >= 0.2f && Random.value < 0.65f) StartCoroutine(StareScare());
                    else StartCoroutine(PassScare());
                    break;
            }
        }

        // на грани слышимости: непонятно, было ли что-то
        void PlayMurmur()
        {
            var camPos = cam.transform.position;
            var dir = Quaternion.Euler(0f, Random.Range(0f, 360f), 0f) * Vector3.forward;
            if (Random.value < 0.65f) PlayAt(ProceduralAudio.Creak(), camPos + dir * 3.5f, 0.3f);
            else PlayAt(ProceduralAudio.Footsteps(), camPos + dir * 5f, 0.25f);
        }

        // громко и близко, но никого нет
        void PlayFalseAlarm()
        {
            var camPos = cam.transform.position;
            var back = -cam.transform.forward;
            back.y = 0f;
            back = back.sqrMagnitude < 1e-3f ? Vector3.back : back.normalized;
            var side = Vector3.Cross(Vector3.up, back);
            switch (Random.Range(0, 5))
            {
                case 0:
                    PlayAt(ProceduralAudio.Footsteps(), camPos + back * 2.5f + side * Random.Range(-1.5f, 1.5f), 0.8f);
                    break;
                case 1:
                    PlayAt(ProceduralAudio.Crash(), camPos + Quaternion.Euler(0f, Random.Range(0f, 360f), 0f) * Vector3.forward * 4.5f, 0.45f);
                    ui.Shake(0.25f);
                    break;
                case 2:
                    PlayAt(ProceduralAudio.Breath(), camPos + back * 0.5f, 0.5f);
                    AddFear(2f);
                    break;
                case 3:
                    // мигание света: экран дважды гаснет
                    sfx.PlayOneShot(ProceduralAudio.Click(), 0.7f);
                    ui.Flash(new Color(0f, 0f, 0f, 0.95f));
                    StartCoroutine(SecondFlicker());
                    break;
                default:
                    PlayAt(ProceduralAudio.Whisper(), camPos + side * (Random.value < 0.5f ? 0.4f : -0.4f), 0.45f);
                    break;
            }
        }

        // ---------- фирменный испуг сущности ----------
        // Настоящий удар от режиссёра страха, не больше двух за визит: сущность пугает по-своему, без нападения.
        enum ScareStyle { Glimpse, Behind, Overhead, Throw, Reflection, Blackout, Approach, Voice, Handprint }

        static ScareStyle StyleOf(EntityKind k) => k switch
        {
            EntityKind.Rusalka or EntityKind.Vodyanoy or EntityKind.Pontianak or EntityKind.Llorona => ScareStyle.Handprint,
            EntityKind.Ghost or EntityKind.Shade or EntityKind.Tunda => ScareStyle.Glimpse,
            EntityKind.Albasty or EntityKind.Zheztyrnak or EntityKind.Kitsune or EntityKind.Shurale or EntityKind.Aswang
                or EntityKind.Changeling => ScareStyle.Behind,
            EntityKind.Kikimora or EntityKind.Lechuza or EntityKind.Jinn or EntityKind.Ubyr or EntityKind.Penanggalan => ScareStyle.Overhead,
            EntityKind.Poltergeist or EntityKind.Domovoi or EntityKind.BellWitch => ScareStyle.Throw,
            EntityKind.Double or EntityKind.BloodyMary or EntityKind.Kuchisake => ScareStyle.Reflection,
            EntityKind.Mara or EntityKind.Cucuy or EntityKind.Karakoncolos or EntityKind.Strigoi or EntityKind.BlackDog => ScareStyle.Blackout,
            EntityKind.Upyr or EntityKind.Jiangshi or EntityKind.Abaasy or EntityKind.MulaSemCabeca or EntityKind.Chupacabra
                or EntityKind.CorpoSeco or EntityKind.Ghoul => ScareStyle.Approach,
            _ => ScareStyle.Voice
        };

        void SignatureScare()
        {
            var k = target.Kind;
            var call = EntitySounds.Special(k) ?? EntitySounds.Call(k) ?? EntitySounds.Loop(k) ?? ProceduralAudio.Whisper();
            var camPos = cam.transform.position;
            var fwd = cam.transform.forward;
            fwd.y = 0f;
            fwd = fwd.sqrMagnitude < 1e-3f ? Vector3.forward : fwd.normalized;
            var side = Vector3.Cross(Vector3.up, fwd);
            float floor = Floor;

            switch (StyleOf(k))
            {
                case ScareStyle.Glimpse:
                {
                    // на краю зрения, на миг
                    // у самого края кадра, но в кадре
                    var pos = EdgeOfView(HalfFovX * Random.Range(0.7f, 0.95f) * (Random.value < 0.5f ? -1f : 1f), 3f);
                    Apparition.Show(target, pos, cam.transform, 0.5f);
                    PlayAt(call, pos, 0.6f);
                    music.Play(Music.Stinger.Boom, 0.3f);
                    AddFear(4f);
                    break;
                }
                case ScareStyle.Behind:
                    PlayAt(call, camPos - fwd * 0.6f, 0.85f);
                    PlayAt(ProceduralAudio.Breath(), camPos - fwd * 0.3f, 0.5f);
                    ui.FrostBurst(2.5f);   // дыхание на затылке — иней по краям кадра
                    ui.Shake(0.2f);
                    AddFear(3f);
                    break;
                case ScareStyle.Handprint:
                    StartCoroutine(HandprintScare(call));
                    AddFear(4f);
                    break;
                case ScareStyle.Overhead:
                    PlayAt(call, camPos + Vector3.up * 1.1f - fwd * 0.3f, 0.85f);
                    ui.Shake(0.3f);
                    AddFear(3f);
                    break;
                case ScareStyle.Throw:
                    PlayAt(ProceduralAudio.Crash(), camPos + side * (Random.value < 0.5f ? 2f : -2f), 1f);
                    PlayAt(call, camPos + side * 1.5f, 0.7f);
                    ui.Shake(0.5f);
                    AddFear(4f);
                    break;
                case ScareStyle.Reflection:
                    // лицо на долю секунды проступает на экране — как отражение в стекле
                    ui.Jumpscare(target, Random.value * 10f, 0.3f);
                    PlayAt(call, camPos + fwd * 0.5f, 0.6f);
                    AddFear(5f);
                    break;
                case ScareStyle.Blackout:
                    StartCoroutine(BlackoutScare(call));
                    AddFear(4f);
                    break;
                case ScareStyle.Approach:
                    StartCoroutine(ApproachScare(call));
                    AddFear(4f);
                    break;
                default:
                    PlayAt(call, lair, 1f);
                    AddFear(2f);
                    break;
            }
            ui.Note(Loc.F("s." + k, Direction(lair)));   // на экране без подписи, остаётся в записях
        }

        // ---------- одержимость ----------
        // В ночь одержимости, когда в кадре живой человек, сущность на 3–4 секунды «надевает» его:
        // вены по телу, чёрные глаза с красными точками, растянутый рот. Не больше трёх раз за ночь.
        float possession, possessionTimer, possessionCooldown;
        int possessionCount;
        const float PossessionTime = 3.5f;

        void UpdatePossession(float dt)
        {
            possessionCooldown -= dt;
            if (possessionTimer > 0f)
            {
                possessionTimer -= dt;
                float elapsed = PossessionTime - possessionTimer;
                possession = Mathf.Min(Mathf.Clamp01(elapsed / 0.4f), Mathf.Clamp01(possessionTimer / 0.7f));
                // лёгкое подёргивание силы — как сбой
                if (Random.value < dt * 4f) possession *= 0.5f;
                return;
            }
            possession = 0f;
            if (!possessedNight || gyroRig == null || possessionCount >= 3 || possessionCooldown > 0f) return;
            if (!gyroRig.PersonInView) return;
            possessionTimer = PossessionTime;
            possessionCooldown = Random.Range(25f, 40f);
            possessionCount++;
            sfx.PlayOneShot(ProceduralAudio.Whisper(), 0.7f * Settings.Sfx);
            music.Play(Music.Stinger.Strings, 0.45f);
            glitch = Mathf.Max(glitch, 0.6f);
            ui.Narrate(Loc.T("n.Possession"));
            AddFear(6f);
        }

        // ---------- сущность показывается во время расследования ----------
        // Как в хоррорах: проходит на краю зрения, мерцает и пропадает; или стоит вдалеке и смотрит —
        // отвёл взгляд, вернул — её нет… и она уже ближе. Не нападает: это страх, а не бой.
        Apparition wanderer;

        // точка на краю зрения: angle — от направления взгляда, dist — от игрока
        Vector3 EdgeOfView(float angle, float dist)
        {
            var fwd = cam.transform.forward;
            fwd.y = 0f;
            fwd = fwd.sqrMagnitude < 1e-3f ? Vector3.forward : fwd.normalized;
            var dir = Quaternion.Euler(0f, angle, 0f) * fwd;
            float limit = RoomLimit(Mathf.Atan2(dir.x, dir.z) * Mathf.Rad2Deg);
            if (limit > 0f) dist = Mathf.Clamp(dist, 1f, Mathf.Max(limit, 1f));   // не за стеной
            var pos = cam.transform.position + dir * dist;
            pos.y = StanceY(target, cam.transform.position.y);
            return pos;
        }

        // проход: медленно плывёт поперёк кадра, мерцает; иногда пропадает и тут же возникает с другой стороны
        IEnumerator PassScare()
        {
            float side = Random.value < 0.5f ? -1f : 1f;
            // входит в кадр с края и плывёт к центру
            var pos = EdgeOfView(side * HalfFovX * Random.Range(0.9f, 1.15f), Random.Range(3.2f, 4.5f));
            var across = Vector3.Cross(Vector3.up, (pos - cam.transform.position).normalized) * -side;
            float seconds = Random.Range(3.5f, 5f);
            wanderer = Apparition.Show(target, pos, cam.transform, seconds, across * Random.Range(0.25f, 0.4f), true, 0.7f);
            var loop = EntitySounds.Loop(target.Kind) ?? EntitySounds.Call(target.Kind);
            if (loop != null) PlayAt(loop, pos, 0.35f);
            AddFear(3f);
            if (Random.value < 0.4f)
            {
                yield return new WaitForSeconds(seconds * 0.6f);
                if (wanderer != null) wanderer.Kill();
                if (phase != Phase.Night) yield break;
                var other = EdgeOfView(-side * HalfFovX * Random.Range(0.4f, 0.7f), Random.Range(2.6f, 3.4f));
                Apparition.Show(target, other, cam.transform, 0.7f, default, false, 0.8f);
                music.Play(Music.Stinger.Boom, 0.35f);
                AddFear(4f);
            }
        }

        // наблюдение: стоит вдалеке и смотрит. Отвернулся и посмотрел снова — она ближе, на миг
        // Стоит в комнате — в проёме, в углу, за мебелью (место по карте глубины, прямо в кадре) — и смотрит.
        // Отвёл взгляд — её там уже нет. Повернулся куда угодно — она стоит рядом, в 1.3–1.8 м,
        // чуть впереди по ходу поворота: входит в кадр вместе с поворотом. Стоит, пока на неё не посмотрят, и пропадает.
        IEnumerator StareScare()
        {
            var pos = PickPosition(target, 0f, -1f, HalfFovX * 0.7f, staging: true);
            var dir = (pos - cam.transform.position).normalized;
            var hide = HideDirection(pos);
            wanderer = Apparition.Show(target, pos, cam.transform, 12f, default, false, 0.6f);
            // выглядывает или голова над мебелью: заметили — через пару секунд медленно прячется за край
            float wait = 12f, seen = 0f, hideAt = Random.Range(1.4f, 2.6f);
            bool hiding = false;
            while (wait > 0f && phase == Phase.Night && Vector3.Angle(cam.transform.forward, dir) < 40f)
            {
                wait -= Time.deltaTime;
                if (IsInView(pos)) seen += Time.deltaTime;
                if (!hiding && hide != Vector3.zero && seen > hideAt)
                {
                    hiding = true;
                    if (wanderer != null) wanderer.SetDrift(hide * 0.35f);
                    wait = Mathf.Min(wait, 1.4f);
                }
                yield return null;
            }
            if (wanderer != null) wanderer.Kill();
            if (phase != Phase.Night || wait <= 0f && !hiding) yield break;

            // отвернулся — её больше нет на том месте. Ждём, когда игрок снова начнёт поворачиваться
            yield return new WaitForSeconds(Random.Range(0.8f, 2f));
            wait = 8f;
            while (wait > 0f && phase == Phase.Night && TurnSpeed < 35f)
            {
                wait -= Time.deltaTime;
                yield return null;
            }
            if (wait <= 0f || phase != Phase.Night) yield break;

            // рядом, сразу за краем кадра по ходу поворота
            var fwd = cam.transform.forward;
            fwd.y = 0f;
            fwd = fwd.sqrMagnitude < 1e-3f ? Vector3.forward : fwd.normalized;
            float side = TurnSign >= 0f ? 1f : -1f;
            var ahead = Quaternion.Euler(0f, side * (HalfFovX + 10f), 0f) * fwd;
            float yaw = Mathf.Atan2(ahead.x, ahead.z) * Mathf.Rad2Deg;
            float limit = RoomLimit(yaw);
            float dist = Random.Range(1.3f, 1.8f);
            if (limit > 0f) dist = Mathf.Clamp(dist, 0.9f, Mathf.Max(limit, 0.9f));   // не в стене
            var near = cam.transform.position + ahead * dist;
            near.y = StanceY(target, cam.transform.position.y);
            var close = Apparition.Show(target, near, cam.transform, 4f, default, false, 0.95f);

            // пугаем в тот миг, когда она попала в кадр
            wait = 4f;
            while (wait > 0f && close != null && !IsInView(near))
            {
                wait -= Time.deltaTime;
                yield return null;
            }
            if (close == null || wait <= 0f) { if (close != null) close.Kill(); yield break; }
            music.Play(Music.Stinger.Boom, 0.7f);
            var call = EntitySounds.Call(target.Kind);
            if (call != null) PlayAt(call, near, 0.8f);
            ui.Shake(0.45f);
            AddFear(7f);
            yield return new WaitForSeconds(0.9f);
            if (close != null) close.Kill();
            ui.Flash(new Color(0f, 0f, 0f, 0.6f));
        }

        // свет гаснет; когда загорается — она стоит ближе, и снова темно
        IEnumerator BlackoutScare(AudioClip call)
        {
            sfx.PlayOneShot(ProceduralAudio.Click(), 0.7f);
            ui.Flash(new Color(0f, 0f, 0f, 0.97f));
            yield return new WaitForSeconds(0.45f);
            if (phase != Phase.Night) yield break;
            var fwd = cam.transform.forward;
            fwd.y = 0f;
            var pos = cam.transform.position + fwd.normalized * 1.8f;
            pos.y = StanceY(target, cam.transform.position.y);
            Apparition.Show(target, pos, cam.transform, 0.35f);
            PlayAt(call, pos, 0.7f);
            yield return new WaitForSeconds(0.3f);
            sfx.PlayOneShot(ProceduralAudio.Click(), 0.5f);
            ui.Flash(new Color(0f, 0f, 0f, 0.95f));
        }

        // мокрые ладони изнутри «стекла» камеры: удар, ещё удар
        IEnumerator HandprintScare(AudioClip call)
        {
            sfx.PlayOneShot(ProceduralAudio.Knock(), 0.5f);
            ui.Handprint();
            ui.Shake(0.25f);
            yield return new WaitForSeconds(0.6f);
            if (phase != Phase.Night) yield break;
            ui.Handprint();
            PlayAt(call, cam.transform.position + cam.transform.forward * 0.4f, 0.6f);
        }

        // шаги из темноты: всё ближе — и тишина
        IEnumerator ApproachScare(AudioClip call)
        {
            var back = -cam.transform.forward;
            back.y = 0f;
            back.Normalize();
            for (int i = 0; i < 3; i++)
            {
                if (phase != Phase.Night) yield break;
                PlayAt(call, cam.transform.position + back * (4.5f - i * 1.4f), 0.6f + i * 0.15f);
                yield return new WaitForSeconds(0.8f);
            }
            ui.Shake(0.15f);
        }

        IEnumerator SecondFlicker()
        {
            yield return new WaitForSeconds(0.35f);
            sfx.PlayOneShot(ProceduralAudio.Click(), 0.5f);
            ui.Flash(new Color(0f, 0f, 0f, 0.9f));
        }

        void ClearEntities()
        {
            ClearPresences();
            foreach (var e in entities) if (e != null) e.Vanish();
            entities.Clear();
        }

        // ---------- события от сущностей ----------

        public bool IsInView(Vector3 pos)
        {
            var vp = cam.WorldToViewportPoint(pos);
            return vp.z > 0f && vp.x > -0.05f && vp.x < 1.05f && vp.y > -0.05f && vp.y < 1.05f;
        }

        // железо бьёт вплотную; в режиме гироскопа к сущности не подойти — дотягиваемся дальше
        float IronRange => arRig != null ? 1.8f : 2.6f;
        // для тех, кто замирает под взглядом (албасты): подпускать вплотную нечестно — она прыгает за спину
        float FrozenIronRange => arRig != null ? 3.2f : 4.5f;
        bool ironNowShown;

        // ночной режим или тепловизор: видно то, что не видно глазу (чёрный пёс)
        public bool SeesHidden => nightVision > 0.5f || tool == Tool.Thermo;

        // вой банши: страх и помехи, сильнее, если она в кадре
        public void OnWail(Entity e)
        {
            AddFear(IsInView(e.transform.position) ? 9f : 5f);
            glitch = 1f;
            ui.Shake(0.35f);
        }

        bool invisibleHinted;

        public void OnThrow(Entity e)
        {
            // невидимку не увидеть — объяснить один раз за охоту
            if (e.Def.Invisible && !invisibleHinted)
            {
                invisibleHinted = true;
                ui.Hint(Loc.T("h.Invisible"));
            }
            AddFear(7f);
            ui.Shake(0.6f);
        }

        // скример: лицо во весь экран, удар струн, вибрация; соляной круг принимает удар на себя
        void Scream(EntityDef def, float seed, float fearAdd)
        {
            music.Play(Music.Stinger.Strings, def.Invisible ? 0.4f : 0.8f);
            if (circle)
            {
                circle = false;
                ui.SaltBurst();
                ui.Flash(new Color(1f, 1f, 1f, 0.4f));
                ui.Message(Loc.T("circle_saved"), 2f);
                sfx.PlayOneShot(ProceduralAudio.Banish(), 0.6f);
                ui.SetProtection(inv);
                return;
            }
            AddFear(fearAdd);
            ui.Jumpscare(def, seed, def.Invisible ? 0.5f : 1f);
            sfx.PlayOneShot(EntitySounds.Attack(def.Kind), 0.8f);
#if UNITY_ANDROID || UNITY_IOS
            if (Settings.Vibration) Handheld.Vibrate();
#endif
        }

        void AddFear(float v)
        {
            fear = Mathf.Clamp(fear + v, 0f, prologue ? 85f : 100f);
            if (fear < 100f || phase != Phase.Night) return;
            if (!faintedThisNight) Faint();
            else GameOver();
        }

        // Первый раз за ночь страх не убивает: в глазах темнеет, игрок приходит в себя, а оно всё ещё здесь.
        void Faint()
        {
            faintedThisNight = true;
            fear = 60f;
            ui.Blackout(2.2f);
            heart.volume = 0.9f * Settings.Ambience;
            heart.Play();
            foreach (var e in entities) if (e != null && e.Alive) e.Repel();
            StartCoroutine(WakeUp());
        }

        IEnumerator WakeUp()
        {
            yield return new WaitForSeconds(2.2f);
            if (phase != Phase.Night) yield break;
            ui.Message(Loc.T("faint"), 4f);
            ui.FrostBurst(3f);
        }

        void UpdateFear(float dt)
        {
            bool calm = true;
            foreach (var e in entities)
            {
                if (!e.Alive || e.Current == Entity.State.Lurking) continue;
                calm = false;
                if (!e.Visible) continue;
                // на мару нельзя смотреть — страх растёт втрое быстрее
                if (Entity.ArchOf(e.Def.Kind) == EntityKind.Mara && IsInView(e.transform.position)) { AddFear(dt * 9f); continue; }
                float d = e.FlatDistance();
                if (d < 3f) AddFear(dt * 7f * (1f - d / 3f) * (candleTime > 0f ? 0.5f : 1f));
            }
            if (calm) fear = Mathf.Max(0f, fear - FearDecay * (candleTime > 0f ? 2f : 1f) * dt);
            ui.SetFear(fear / 100f);
        }

        void UpdateAtmosphere(float dt)
        {
            drone.volume = Mathf.MoveTowards(drone.volume, (0.35f + fear / 100f * 0.4f) * Settings.Ambience, dt * 0.3f);

            // сердце бьётся чаще со страхом
            heartTimer -= dt;
            if (fear > 15f && heartTimer <= 0f)
            {
                heart.volume = Mathf.Lerp(0.2f, 0.9f, fear / 100f) * Settings.Ambience;
                heart.Play();
                heartTimer = Mathf.Lerp(1.1f, 0.38f, fear / 100f);
            }
        }

        // ---------- жесты ----------

        void HandleInput(float dt)
        {
            bellCooldown -= dt;
            var g = gestures.Tick(dt, Time.time, ui.IsOverButton);
            UpdateLantern(gestures.Holding, dt);
            if (g == ItemKind.Bell) RingBell();
            else if (g.HasValue) Use(g.Value);
        }

        // сущность ближе всего к центру экрана в пределах угла и дистанции
        Entity Target(float maxAngle, float maxDist)
        {
            Entity best = null;
            float bestAngle = maxAngle;
            foreach (var e in entities)
            {
                if (!e.Visible) continue;
                var to = e.transform.position - cam.transform.position;
                float a = Vector3.Angle(cam.transform.forward, to);
                if (a < bestAngle && e.FlatDistance() <= maxDist) { bestAngle = a; best = e; }
            }
            return best;
        }

        // Применить предмет «в цель» — в сущность у центра экрана.
        void Use(ItemKind item)
        {
            var def = Catalog.Get(item);
            float angle = item switch { ItemKind.Iron => 35f, ItemKind.Wormwood => 35f, ItemKind.Mirror => 25f, _ => 20f };
            float range = item switch { ItemKind.Iron => IronRange, ItemKind.Wormwood => 4f, ItemKind.Mirror => 5f, _ => 4.5f };

            if (item == ItemKind.Iron)
            {
                if (inv.Iron <= 0) { Empty(Loc.F("no_more", def.Name)); return; }
                // албасты и её родня замирают под взглядом и сами не подходят — железо достаёт их дальше
                var frozen = Target(angle, FrozenIronRange);
                if (frozen != null && Entity.ArchOf(frozen.Def.Kind) == EntityKind.Albasty) range = FrozenIronRange;
                if (Target(angle, range) == null)
                {
                    var far = Target(30f, 6f);
                    // те, кто ходит только без взгляда, сами не подойдут, пока на них смотришь — так и скажем
                    string key = far == null ? "nobody" : Entity.ArchOf(far.Def.Kind) == EntityKind.Albasty ? "too_far_look" : "too_far";
                    ui.Message(Loc.T(key), 3f);
                    return;
                }
            }
            if (!prologue && !inv.Use(item)) { Empty(Loc.F("no_more", def.Name)); return; }   // в обучении не тратится

            switch (item)
            {
                case ItemKind.Salt: sfx.PlayOneShot(ProceduralAudio.SaltThrow(), 1f); ui.SaltBurst(); break;
                case ItemKind.Iron: sfx.PlayOneShot(ProceduralAudio.IronStrike(), 1f); ui.Flash(new Color(1f, 1f, 1f, 0.5f)); break;
                case ItemKind.Mirror: sfx.PlayOneShot(ProceduralAudio.Shimmer(), 1f); ui.Flash(new Color(0.8f, 0.9f, 1f, 0.6f)); break;
                case ItemKind.Wormwood: sfx.PlayOneShot(ProceduralAudio.Whoosh(), 1f); ui.Smoke(); break;
            }
            ui.Supply($"{def.Name}: {inv.Label(item)}");

            var t = Target(angle, range);
            if (t == null) { ui.Message(Loc.T("wasted"), 1.2f); return; }
            if (t.Def.Bane == item) BanishEntity(t);
            else WrongItem(t);
        }

        void RingBell()
        {
            if (bellCooldown > 0f) return;
            bellCooldown = 1.2f;
            if (inv.Bell <= 0) { Empty(Loc.T("bell_cracked")); return; }
            inv.Bell--;
            sfx.PlayOneShot(ProceduralAudio.BellRing(), 1f);
            ui.Supply($"{Catalog.Get(ItemKind.Bell).Name}: {inv.Bell}");

            // мару звон будит всегда; остальных, кто боится колокольчика, — если повернуться в их сторону
            bool hit = false;
            foreach (var e in entities)
            {
                if (!e.Alive || e.Current != Entity.State.Manifest) continue;
                if (e.Def.Kind == EntityKind.Mara) { BanishEntity(e); hit = true; continue; }
                if (e.Def.Bane != ItemKind.Bell) continue;
                var to = e.transform.position - cam.transform.position;
                to.y = 0f;
                var fwd = cam.transform.forward;
                fwd.y = 0f;
                if (Vector3.Angle(fwd, to) < 45f) { BanishEntity(e); hit = true; }
                else e.Provoke();
            }
            if (!hit)
            {
                var visible = Target(30f, 6f);
                if (visible != null) WrongItem(visible);
            }
        }

        Entity litEntity;

        void UpdateLantern(bool on, float dt)
        {
            on &= inv.Battery > 0f;
            if (on)
            {
                inv.Battery = Mathf.Max(0f, inv.Battery - 9f * (Progress.SlowLantern ? 0.75f : 1f) * (modifier == Modifier.NewMoon ? 2f : 1f) * dt);
                if (inv.Battery <= 0f) Empty(Loc.T("lantern_out"));
            }
            ui.SetLantern(on, inv.Battery);

            // луч шире прицела (в портрете кадр всего ±15°) и «прилипает»: поймал — держи примерно, рука может дрожать
            Entity lit = null;
            if (on)
            {
                if (litEntity != null && litEntity.Visible && litEntity.FlatDistance() <= 7f
                    && Vector3.Angle(cam.transform.forward, litEntity.transform.position - cam.transform.position) < 34f)
                    lit = litEntity;
                else lit = Target(26f, 7f);
            }
            litEntity = lit;
            foreach (var e in entities)
            {
                e.Lit = e == lit;
                if (e == lit && e.Def.Bane == ItemKind.Lantern && e.Exposure > e.ExposureNeeded) BanishEntity(e);
            }
        }

        void WrongItem(Entity e)
        {
            wrongItemUsed = true;
            e.Provoke();
            AddFear(8f);
            sfx.PlayOneShot(ProceduralAudio.Fail(), 0.6f);
            ui.Message(Loc.T("no_effect"), 1.5f);
        }

        void Empty(string text)
        {
            sfx.PlayOneShot(ProceduralAudio.Fail(), 0.5f);
            ui.Message(text, 1.5f);
        }
    }
}
