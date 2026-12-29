using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;

namespace GhostWard
{
    // Ночь. В доме спят несколько сущностей, каждая — в своём углу (проём, угол, за мебелью, под потолком).
    // Их сон тревожат время, шум, свет фонаря в их угол и шаги рядом; у каждой — свой нрав из предания
    // (албасты затихает под взглядом, боящиеся света от фонаря только успокаиваются).
    // Перед пробуждением — знаки из её угла: скрип, шёпот, стук; на самом краю — фигура на миг.
    // Проснувшаяся выходит, бродит, может броситься — и возвращается спать. Изгнать можно только тем,
    // чего она боится (подсказка — при первой встрече). Цель — дожить до рассвета.
    //
    // Приборы лежат в рюкзаке, и каждый чувствует только тех, о ком он в преданиях:
    //  ЭМП — тех, кто тревожит стрелку (улика «ЭМП»); чем беспокойнее спящая, тем выше;
    //  тепловизор — холодных (синее пятно в углу, ниже нуля) и оставляющих следы (цепочка к её углу);
    //  ночная камера — видимых лишь во тьме: в их углу мелькает силуэт, без камеры они бледные;
    //  радио — глушащих эфир (помехи, если навести) и говорящих (ответ на вопрос вслух — но вопрос их будит).
    // Шёпот и стук слышны без приборов.
    public partial class Game
    {
        class Presence
        {
            public EntityDef Def;
            public Vector3 Home;
            public float Unrest, Rate, Seed;
            public Entity Body;                  // проснулась и ходит; null — спит в своём углу
            public float AwakeTime, AwakeLimit, SleepFor;
            public bool Gone, Met, Attacked;
            public int Warned;                   // сколько знаков пробуждения уже было
            public float SignTimer, GlimpseCooldown, Pulse;
            public GameObject Cold;
            public Material ColdMat;
            public readonly HashSet<Evidence> Seen = new();   // что из её примет игрок заметил этой ночью
            public bool Awake => Body != null;
            public Vector3 Where => Body != null && Body.Alive ? Body.transform.position : Home;
        }

        readonly List<Presence> presences = new();
        float allGoneIn = -1f;
        EntityDef lastAttacker;
        bool hasAttacker;   // кто бросался последним — его имя на экране поражения
        bool heardThisNight, playerHidden, bagHinted, unrestHinted, radioTapHinted;
        float noiseCooldown;

        // сколько спит в доме и сколько может бродить одновременно
        int PresenceCount => prologue ? 1 : dailyMode ? 3 : night <= 1 ? 2 : night <= 3 ? 3 : 4;
        int MaxAwake => prologue || night <= 1 ? 1 : 2;
        static readonly float[] WarnAt = { 0.35f, 0.6f, 0.8f };

        // ---------- начало ночи ----------

        void StartNight()
        {
            ClearEntities();
            night++;
            fear = Mathf.Min(fear, 20f);
            gestures.Reset();
            if (photo != null) Destroy(photo);
            photo = null;
            bonusTaken = overXpGiven = faintedThisNight = false;
            nightXp = 0;
            stashesThisNight = 0;
            stashTimer = Random.Range(30f, 50f);
            if (night == 1) director.NewGame(); else director.NewVisit();
            DestroyStash();
            ui.SetTool(tool);
            ui.SetProtection(inv);
            ui.CloseBag();
            music.ClearTheme();
            modifier = prologue ? Modifier.None : dailyMode ? Daily.Modifier : Modifiers.Roll(night);
            heardThisNight = wrongItemUsed = false;
            ironNowShown = false;
            // ночь «одержимости»: со второй ночи в трети ночей; в тестовой сборке — всегда
            possessedNight = !prologue && (Unlocks.TestUnlockAll || night >= 2 && Random.value < 0.35f);
            possession = possessionTimer = 0f;
            possessionCooldown = Random.Range(8f, 15f);
            possessionCount = 0;
            nameMusicPlayed = false;
            invisibleHinted = false;
            proStep = 0;
            proTimer = proIdle = 0f;
            possessionShown = animalShown = false;
            thunderTimer = Random.Range(10f, 18f);
            thunderMask = 0f;
            circle = tumar = false;
            candleTime = 0f;
            ui.SetCandle(false);
            ui.SetModifier(modifier == Modifier.None ? "" : Modifiers.Name(modifier));
            ui.ShowHud();
            ui.SetHidden(false);
            string title = prologue ? Loc.T("prologue") : Loc.F("night_n", night);
            ui.SetNightTitle(title);
            ui.LogNight(title);
            ui.SetClock(0f);
            ui.SetPhase("", false);
            ui.ClearEvidence();
            mic.Begin();

            // осмотр — только если комната ещё не осмотрена (начало игры)
            steps.Reset();
            walkHinted = false;
            scanFailTime = scanWait = 0f;
            ceilingAsked = false;
            if ((gyroRig != null || arRig != null) && map.Coverage < ScanCoverage)
            {
                phase = Phase.Scan;
                ui.ShowPosture(arRig == null);
                ui.SetScan(0f);
                if (prologue)
                {
                    ui.Message(Loc.T("pro_intro"), 7f);
                    Step(1);
                }
                else ui.Message(Loc.T("scan_msg"), 4f);
            }
            else BeginNight();
        }

        void BeginNight()
        {
            ui.SetScan(-1f);
            nightTime = 0f;
            noiseCooldown = 0f;
            radioCooldown = 0f;
            radioAnswerIn = -1f;
            quietTime = heardTime = 0f;
            allGoneIn = -1f;
            hasAttacker = false;
            nextVisionSwitch = Random.Range(12f, 20f);
            nightVisionTarget = 0f;
            floorY = arRig != null && arRig.TryFloor(out float planeY) ? planeY : cam.transform.position.y - PhoneHeight;

            phase = Phase.Night;
            ui.SetPhase("", false);
            ui.SetCameraOverlay(Settings.Vision);
            ui.SetGuided(prologue);   // компас-указатель — только в обучении
            CreatePresences();

            string intro = dailyMode ? Loc.T("daily_intro") : prologue ? "" : night == 1 ? Loc.T("night_intro") : Loc.F("night_more", presences.Count);
            if (modifier != Modifier.None) intro = JoinLines(intro, $"<b>{Modifiers.Name(modifier)}.</b> {Modifiers.Desc(modifier)}");
            if (prologue) Step(2);
            else if (intro != "") ui.Message(intro, 7f);
            music.Play(Music.Stinger.Swell, 0.25f);
            if (Beginner && !bagHinted) { bagHinted = true; ui.Hint(Loc.T("h.Bag")); }
        }

        void CreatePresences()
        {
            ClearPresences();
            var picked = new List<EntityDef>();
            if (prologue) picked.Add(Catalog.Get(EntityKind.Ghost));
            else
            {
                if (dailyMode) picked.Add(Catalog.Get(Daily.Entity));
                // тест: сущность, выбранная в дневнике кнопкой «Тест: следующей ночью»
                int test = PlayerPrefs.GetInt("test_next", -1);
                if (Unlocks.TestUnlockAll && test >= 0 && test < Catalog.Entities.Length)
                {
                    PlayerPrefs.DeleteKey("test_next");
                    var t = Catalog.Entities[test];
                    if (!picked.Contains(t)) picked.Add(t);
                }
                int guard = 0;
                while (picked.Count < PresenceCount && guard++ < 300)
                {
                    var d = Catalog.Entities[Random.Range(0, Catalog.Entities.Length)];
                    if (picked.Contains(d)) continue;
                    // невидимок не больше одной: их отличают только по звуку и броскам
                    if (d.Invisible && picked.Exists(x => x.Invisible)) continue;
                    picked.Add(d);
                }
            }

            foreach (var def in picked)
            {
                var p = new Presence { Def = def, Rate = Random.Range(0.7f, 1.3f), Seed = Random.value * 10f };
                p.Home = PickHome(def);
                p.Unrest = prologue ? 0f : Random.Range(0f, 0.25f);   // просыпаются не разом
                p.SignTimer = Random.Range(6f, 14f);
                p.GlimpseCooldown = Random.Range(2f, 5f);
                if (Catalog.Has(def, Evidence.Frost)) CreateColdSpot(p);
                EntitySounds.Prewarm(def.Kind);
                presences.Add(p);
            }
        }

        // свой угол: по повадке логова, и не там же, где спит другая (не ближе 50° по кругу)
        Vector3 PickHome(EntityDef def)
        {
            var best = Vector3.zero;
            float bestGap = -1f;
            for (int attempt = 0; attempt < 8; attempt++)
            {
                var pos = PickPosition(def, def.Lair == Lair.Behind ? 140f : 0f, -1f);
                if (def.Lair == Lair.Ceiling && def.Stance != Stance.Ceiling) pos.y = Floor + CeilingHeight - 0.5f;
                float yaw = YawTo(pos), gap = 360f;
                foreach (var other in presences)
                    gap = Mathf.Min(gap, Mathf.Abs(Mathf.DeltaAngle(yaw, YawTo(other.Home))));
                if (gap >= 50f) return pos;
                if (gap > bestGap) { bestGap = gap; best = pos; }
            }
            return best;
        }

        void ClearPresences()
        {
            foreach (var p in presences) DestroyColdSpot(p);
            presences.Clear();
            ClearPrints();
        }

        Presence PresenceOf(Entity e)
        {
            if (e == null) return null;
            foreach (var p in presences) if (p.Body == e) return p;
            return null;
        }

        bool AnyAwake()
        {
            foreach (var p in presences) if (p.Awake) return true;
            return false;
        }

        // на кого «смотрит» режиссёр страха: самая беспокойная из спящих (если все ходят — из бродящих)
        Presence Focus()
        {
            Presence best = null;
            foreach (var p in presences)
            {
                if (p.Gone) continue;
                if (best == null || best.Awake && !p.Awake || best.Awake == p.Awake && p.Unrest > best.Unrest) best = p;
            }
            return best;
        }

        // ---------- ход ночи ----------

        void UpdateNight(float dt)
        {
            var focus = Focus();
            if (focus != null) { target = focus.Def; lair = focus.Home; }

            HandleInput(dt);
            if (phase != Phase.Night) return;   // предмет мог закончить ночь (страх 100)
            UpdateHearing(dt);
            UpdatePresences(dt);
            if (prologue) UpdatePrologue(dt);
            UpdateTools(dt);
            UpdateColdSpots(dt);
            UpdatePrints(dt);
            UpdatePossession(dt);
            UpdateThermalLife();
            UpdateRadio(dt);
            UpdatePhoto();
            if (allGoneIn >= 0f)
            {
                allGoneIn -= dt;
                if (allGoneIn < 0f) Dawn();
            }
        }

        // шум выдаёт игрока тем, кто уже ходит; тишина и неподвижность прячут — и спящие спят крепче
        void UpdateHearing(float dt)
        {
            heardTime -= dt;
            bool awake = AnyAwake();
            bool noisy = mic.Loud || modifier == Modifier.Silence && mic.Speaking;
            if (awake && noisy && heardTime <= 0f && thunderMask <= 0f)
            {
                heardTime = 3f;
                heardThisNight = true;
                ui.Message(Loc.T("heard"), 1.5f);
            }
            bool still = TurnSpeed < 10f && !gestures.Pressing && (!mic.Available || !mic.Speaking);
            quietTime = still ? quietTime + dt : 0f;
            playerHidden = quietTime > 2.5f && heardTime <= 0f;
            foreach (var p in presences)
            {
                if (!p.Awake) continue;
                var b = p.Body;
                b.SpeedMul = heardTime > 0f ? 2.2f : playerHidden ? 0.35f : 1f;
                if (candleTime > 0f && b.Def.Bane == ItemKind.Lantern) b.SpeedMul *= 0.6f;   // свеча держит боящихся света
                // боится железа и уже на расстоянии удара — подсказать, что пора бить (раз за ночь)
                if (!ironNowShown && b.Def.Bane == ItemKind.Iron && b.Visible && b.FlatDistance() <= IronRange
                    && AngleTo(b.transform.position) < 35f)
                {
                    ironNowShown = true;
                    ui.Hint(Loc.T("h.IronNow"));
                }
            }
            ui.SetHidden(playerHidden && awake);
        }

        void UpdatePresences(float dt)
        {
            noiseCooldown -= dt;
            bool loud = mic.Loud && noiseCooldown <= 0f && thunderMask <= 0f;
            if (loud) noiseCooldown = 2.5f;
            bool lantern = gestures.Holding && inv.Battery > 0f;
            int awake = 0;
            foreach (var p in presences) if (p.Awake) awake++;
            // чем дальше ночей, тем беспокойнее сон: от ~2.5 мин до ~1.3 мин от покоя до пробуждения
            float baseRate = Mathf.Lerp(1f / 150f, 1f / 80f, Ramp(night));
            var camPos = cam.transform.position;

            foreach (var p in presences)
            {
                if (p.Gone) continue;
                p.Pulse -= dt;
                p.GlimpseCooldown -= dt;
                if (p.Awake)
                {
                    if (!prologue) p.AwakeTime += dt;
                    // побродила своё — уходит спать; не посреди броска и не под лучом фонаря
                    if (p.AwakeTime > p.AwakeLimit && p.Body.Current == Entity.State.Manifest && !p.Body.Lit) p.Body.Repel();
                    continue;
                }

                if (p.SleepFor > 0f) p.SleepFor -= dt;
                var toHome = p.Home - camPos;
                toHome.y = 0f;
                float dist = toHome.magnitude, angle = AngleTo(p.Home);
                float grow = 0f;
                if (!prologue)
                {
                    if (p.SleepFor <= 0f)
                    {
                        float rate = baseRate * p.Rate * (playerHidden ? 0.5f : 1f);
                        // албасты под взглядом замирает и затихает, без взгляда — подбирается быстрее
                        if (Entity.ArchOf(p.Def.Kind) == EntityKind.Albasty) rate *= angle < 30f ? -0.6f : 1.4f;
                        grow += rate * dt;
                    }
                    if (loud) grow += 0.08f;
                    // фонарь в её угол будит; тех, кто боится света, — наоборот, успокаивает
                    if (lantern && angle < 26f && dist < 7f) grow += (p.Def.Bane == ItemKind.Lantern ? -0.12f : 0.10f) * dt;
                    if (dist < 1.3f) grow += 0.12f * dt;   // стоит у самой её постели
                }
                if (grow > 0f) grow *= (tumar ? 0.6f : 1f) * (modifier == Modifier.FullMoon ? 1.5f : 1f);
                p.Unrest = Mathf.Clamp01(p.Unrest + grow);
                Warn(p);
                SleepSigns(p, dt, angle);
                if (p.Unrest >= 1f && awake < MaxAwake && !prologue) { Wake(p); awake++; }
            }
        }

        // знаки перед пробуждением — из её угла: скрип, шёпот или стук, на самом краю — фигура на миг
        void Warn(Presence p)
        {
            int reached = 0;
            while (reached < WarnAt.Length && p.Unrest >= WarnAt[reached]) reached++;
            if (reached <= p.Warned) return;
            p.Warned = reached;
            int level = reached - 1;
            bool whisper = Catalog.Has(p.Def, Evidence.Whisper), knock = Catalog.Has(p.Def, Evidence.Knock);
            var clip = whisper ? ProceduralAudio.Whisper() : knock ? ProceduralAudio.Knock()
                : level == 0 ? ProceduralAudio.Creak() : EntitySounds.Call(p.Def.Kind) ?? ProceduralAudio.Creak();
            PlayAt(clip, p.Home, 0.5f + level * 0.2f);
            if (whisper) p.Seen.Add(Evidence.Whisper);
            if (knock) p.Seen.Add(Evidence.Knock);
            AddFear(1.5f + level);
            if (level == 2)
            {
                glitch = Mathf.Max(glitch, 0.6f);
                if (!p.Def.Invisible && IsInView(p.Home)) Apparition.Show(p.Def, p.Home, cam.transform, 0.3f, default, true, 0.5f);
            }
            if (Beginner && !unrestHinted && level >= 1) { unrestHinted = true; ui.Hint(Loc.T("h.Unrest")); }
        }

        // приметы спящей сами по себе: шёпот, стук, холодные следы к её углу, всплеск ЭМП;
        // в ночной камере — силуэт в её углу
        void SleepSigns(Presence p, float dt, float angle)
        {
            if (Catalog.Has(p.Def, Evidence.NightVision) && nightVision > 0.9f && angle < 30f && p.GlimpseCooldown <= 0f)
            {
                Apparition.Show(p.Def, p.Home, cam.transform, 0.45f + p.Unrest * 0.6f, default, true, 0.55f + p.Unrest * 0.3f);
                p.GlimpseCooldown = Random.Range(5f, 9f) * (1f - p.Unrest * 0.4f);
                p.Seen.Add(Evidence.NightVision);
                AddFear(2f);
            }

            p.SignTimer -= dt * (0.6f + p.Unrest);
            if (p.SignTimer > 0f) return;
            p.SignTimer = Random.Range(12f, 20f);
            var options = new List<Evidence>();
            foreach (var c in p.Def.Clues)
                if (c is Evidence.Whisper or Evidence.Knock or Evidence.Prints or Evidence.Compass) options.Add(c);
            if (options.Count == 0) return;
            var clue = options[Random.Range(0, options.Count)];
            switch (clue)
            {
                case Evidence.Whisper: PlayAt(ProceduralAudio.Whisper(), p.Home, 0.35f + p.Unrest * 0.5f); p.Seen.Add(clue); break;
                case Evidence.Knock: PlayAt(ProceduralAudio.Knock(), p.Home, 0.4f + p.Unrest * 0.5f); p.Seen.Add(clue); break;
                case Evidence.Prints: if (prints.Count == 0) SpawnPrints(p, false); break;
                case Evidence.Compass: p.Pulse = 6f; break;
            }
        }

        void Wake(Presence p)
        {
            float aggression = 1f + Mathf.Min(night - 1, 10) * 0.02f;
            p.Body = Entity.Create(p.Def, p.Home, cam, this, aggression, Random.Range(2.5f, 4f));
            p.Body.GoesHome = true;
            entities.Add(p.Body);
            p.AwakeTime = 0f;
            p.AwakeLimit = prologue ? 9999f : Random.Range(45f, 70f);
            p.Attacked = false;
            p.Unrest = 1f;
            music.SetTheme(p.Def.Kind);
            music.Play(Music.Stinger.Swell, 0.45f);
            glitch = Mathf.Max(glitch, 0.5f);
            if (Catalog.Has(p.Def, Evidence.Prints)) SpawnPrints(p, true);   // идёт — следы из её угла к игроку
        }

        // Сущность ушла спать (Entity, Retreating): снова в своём углу, но уже не в глубоком сне
        public void OnReturnedHome(Entity e)
        {
            entities.Remove(e);
            var p = PresenceOf(e);
            if (p != null)
            {
                p.Body = null;
                p.Unrest = p.Attacked ? 0.3f : 0.5f;
                p.SleepFor = 10f;
                p.Warned = p.Unrest >= WarnAt[0] ? 1 : 0;
            }
            if (!AnyAwake()) music.ClearTheme();
        }

        public void OnManifest(Entity e)
        {
            if (!nameMusicPlayed)
            {
                nameMusicPlayed = true;
                music.Play(Music.Stinger.Boom, 0.7f);
            }
            var p = PresenceOf(e);
            if (p == null || p.Met) return;
            // первая встреча за ночь: кто это и чем её прогнать
            p.Met = true;
            var k = e.Def.Kind;
            bool isNew = !Catalog.Seen(k);
            Catalog.MarkSeen(k);
            Know.LearnName(k);
            Know.LearnHabits(k);
            Know.LearnDefense(k);
            if (isNew) Trophies.OnSeen();
            if (prologue)
            {
                if (proStep == 4) Step(5);
                return;
            }
            ui.Message(isNew ? e.Def.Hint + "\n\n" + Loc.T("new_entry") : e.Def.Hint, isNew ? 6f : 4f);
        }

        public void OnAttack(Entity e)
        {
            lastAttacker = e.Def;
            hasAttacker = true;
            var p = PresenceOf(e);
            if (p != null) p.Attacked = true;
            Scream(e.Def, e.Seed, e.Def.Invisible ? 15f : 22f);
        }

        // изгнание — нужным предметом: она уходит до конца ночи; изгнал всех — рассвет раньше
        void BanishEntity(Entity e)
        {
            if (e == null || !e.Alive) return;
            e.Banish();
            var p = PresenceOf(e);
            if (p == null) return;
            p.Gone = true;
            p.Met = true;
            p.Body = null;
            DestroyColdSpot(p);
            Trophies.OnBanish(!heardThisNight);
            string line = Loc.F("verdict_banished", p.Def.Name);
            ui.Message(line, 2.5f);
            ui.Note(line);
            if (!AnyAwake()) music.ClearTheme();
            bool all = true;
            foreach (var q in presences) if (!q.Gone) all = false;
            if (all) allGoneIn = 2f;
        }

        // без ночной камеры видимые лишь во тьме — бледные, почти прозрачные
        public bool DimFor(EntityDef def) => Catalog.Has(def, Evidence.NightVision) && !SeesHidden;

        // ---------- приборы ----------
        // Каждый прибор чувствует только «своих»: остальных он не замечает, куда ни наведи.

        void UpdateTools(float dt)
        {
            var camPos = cam.transform.position;
            var fwd = cam.transform.forward;
            float emfTarget = 1f + Mathf.PerlinNoise(Time.time * 0.7f, 0f) * 0.6f;
            float thermoTarget = 19.5f + Mathf.PerlinNoise(Time.time * 0.3f, 7f);
            Presence emfSource = null, coldSource = null, staticSource = null;
            foreach (var p in presences)
            {
                if (p.Gone) continue;
                float angle = Vector3.Angle(fwd, p.Where - camPos);
                if (Catalog.Has(p.Def, Evidence.Compass) && angle < 35f)
                {
                    float level = p.Awake ? 5f : 2f + p.Unrest * 2.5f + (p.Pulse > 0f ? 1.5f : 0f) + Mathf.PerlinNoise(Time.time * 2f, p.Seed);
                    if (level > emfTarget) { emfTarget = Mathf.Min(level, 5f); emfSource = p; }
                }
                bool frost = Catalog.Has(p.Def, Evidence.Frost);
                if (angle < 30f && (frost || Catalog.Has(p.Def, Evidence.Prints)))
                {
                    float t = frost ? (p.Awake ? -6f : -2.5f) : 11f;
                    if (t < thermoTarget) { thermoTarget = t; coldSource = p; }
                }
                if (Catalog.Has(p.Def, Evidence.Static) && angle < 35f) staticSource = p;
            }
            emf = Mathf.MoveTowards(emf, emfTarget, dt * 6f);
            thermo = Mathf.MoveTowards(thermo, thermoTarget, dt * 4f);

            var plain = new Color(0.86f, 0.83f, 0.76f);
            switch (tool)
            {
                case Tool.Emf:
                    int level = Mathf.Clamp(Mathf.RoundToInt(emf), 1, 5);
                    ui.SetToolReadout("EMF  " + new string('■', level) + new string('□', 5 - level),
                        level >= 5 ? new Color(1f, 0.3f, 0.25f) : level >= 3 ? new Color(1f, 0.8f, 0.4f) : plain);
                    beepTimer -= dt;
                    if (level >= 2 && beepTimer <= 0f)
                    {
                        sfx.PlayOneShot(ProceduralAudio.Beep(), 0.25f + level * 0.1f);
                        beepTimer = 1.4f / level;
                    }
                    if (emfSource != null && level >= 3) emfSource.Seen.Add(Evidence.Compass);
                    break;
                case Tool.Thermo:
                    ui.SetToolReadout($"{thermo:0.0} °C", thermo < 0f ? new Color(0.6f, 0.85f, 1f) : plain);
                    if (coldSource != null && thermo < 0.5f) coldSource.Seen.Add(Evidence.Frost);
                    break;
                case Tool.Night:
                    ui.SetToolReadout(Loc.T("night_on"), new Color(0.4f, 1f, 0.55f));
                    break;
                case Tool.Radio:
                    ui.SetToolReadout(Loc.T("radio_listen"), plain);
                    staticNoise.volume = Mathf.Max(staticNoise.volume, (staticSource != null ? 0.5f : 0.08f) * Settings.Ambience);
                    if (staticSource != null)
                    {
                        glitch = Mathf.Max(glitch, 0.85f);
                        staticSource.Seen.Add(Evidence.Static);
                    }
                    break;
            }
        }

        // радио духов: вопрос вслух (без микрофона — касание экрана); отвечают только говорящие — и просыпаются
        void UpdateRadio(float dt)
        {
            radioCooldown -= dt;
            if (tool == Tool.Radio && !mic.Available && !radioTapHinted)
            {
                radioTapHinted = true;
                ui.Hint(Loc.T("pro_6b"));
            }
            if (tool == Tool.Radio && radioCooldown <= 0f)
            {
                bool asked = mic.Speaking;
                if (!mic.Available)
                {
                    var ptr = Pointer.current;
                    asked = ptr != null && ptr.press.wasPressedThisFrame && !ui.IsOverButton(ptr.position.ReadValue());
                }
                if (asked)
                {
                    radioCooldown = 7f;
                    radioAnswerIn = 1.3f;
                    sfx.PlayOneShot(ProceduralAudio.Click(), 0.6f);
                }
            }
            if (radioAnswerIn > 0f)
            {
                radioAnswerIn -= dt;
                if (radioAnswerIn <= 0f) RadioAnswer();
            }
        }

        void RadioAnswer()
        {
            Presence who = null;
            float best = 999f;
            foreach (var p in presences)
            {
                if (p.Gone || !Catalog.Has(p.Def, Evidence.Radio)) continue;
                float a = AngleTo(p.Where);
                if (a < best) { best = a; who = p; }
            }
            if (who == null)
            {
                staticNoise.volume = 0.3f * Settings.Ambience;
                ui.Message(Loc.T("radio_silence"), 2f);
                return;
            }
            sfx.PlayOneShot(ProceduralAudio.RadioVoice(), 1f);
            ui.Message(Loc.F("radio", Loc.T("radio_" + Random.Range(1, RadioAnswerCount + 1))), 3f);
            who.Seen.Add(Evidence.Radio);
            glitch = 1f;
            AddFear(4f);
            if (!who.Awake && !prologue) who.Unrest = Mathf.Min(1f, who.Unrest + 0.06f * (tumar ? 0.6f : 1f));
        }

        // ---------- холод и следы (тепловизор) ----------

        void CreateColdSpot(Presence p)
        {
            p.Cold = GameObject.CreatePrimitive(PrimitiveType.Quad);
            p.Cold.name = "ColdSpot";
            Destroy(p.Cold.GetComponent<Collider>());
            p.Cold.transform.position = p.Home;
            p.Cold.transform.localScale = Vector3.one * 1.4f;
            p.ColdMat = new Material(Shader.Find("GhostWard/ColdSpot"));
            var mr = p.Cold.GetComponent<MeshRenderer>();
            mr.sharedMaterial = p.ColdMat;
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        }

        static void DestroyColdSpot(Presence p)
        {
            if (p.Cold != null) Destroy(p.Cold);
            if (p.ColdMat != null) Destroy(p.ColdMat);
            p.Cold = null;
            p.ColdMat = null;
        }

        void UpdateColdSpots(float dt)
        {
            foreach (var p in presences)
            {
                if (p.Cold == null) continue;
                bool show = tool == Tool.Thermo && !p.Gone;
                float a = Mathf.MoveTowards(p.ColdMat.GetFloat("_Alpha"), show ? (p.Awake ? 0.5f : 0.9f) : 0f, dt * 2f);
                p.ColdMat.SetFloat("_Alpha", a);
                var dir = p.Cold.transform.position - cam.transform.position;
                if (dir.sqrMagnitude > 1e-4f) p.Cold.transform.rotation = Quaternion.LookRotation(dir, Vector3.up);
            }
        }

        // Цепочка холодных следов по полу, видна только в тепловизоре, тает через 14 с.
        // Спит — следы ведут от игрока к её углу; проснулась — из её угла к игроку.
        const float PrintsLife = 14f;
        readonly List<(GameObject go, Material mat, float appear)> prints = new();
        float printsTime;
        Presence printsOwner;

        void SpawnPrints(Presence p, bool coming)
        {
            ClearPrints();
            printsOwner = p;
            var camPos = cam.transform.position;
            var dir = p.Home - camPos;
            dir.y = 0f;
            float len = dir.magnitude;
            if (len < 1e-3f) { dir = Vector3.forward; len = 1f; }
            dir /= len;
            var side = Vector3.Cross(Vector3.up, dir);
            int count = Mathf.Clamp(Mathf.FloorToInt((len - 0.7f) / 0.36f), 3, 10);
            var step = coming ? -dir : dir;
            var start = (coming ? p.Home - dir * 0.3f : camPos + dir * 0.7f) + side * Random.Range(-0.3f, 0.3f);
            start.y = Floor + 0.01f;
            float yaw = Mathf.Atan2(step.x, step.z) * Mathf.Rad2Deg;
            var shader = Shader.Find("GhostWard/Footprint");
            for (int k = 0; k < count; k++)
            {
                var go = GameObject.CreatePrimitive(PrimitiveType.Quad);
                go.name = "Print";
                Destroy(go.GetComponent<Collider>());
                go.transform.position = start + step * (k * 0.36f) + side * (k % 2 == 0 ? -0.09f : 0.09f);
                go.transform.rotation = Quaternion.Euler(90f, yaw, 0f);
                go.transform.localScale = new Vector3(0.13f, 0.28f, 1f);
                var mat = new Material(shader);
                mat.SetFloat("_Mirror", k % 2);
                mat.SetFloat("_Alpha", 0f);
                var mr = go.GetComponent<MeshRenderer>();
                mr.sharedMaterial = mat;
                mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                prints.Add((go, mat, k * 0.3f));
            }
            printsTime = PrintsLife;
        }

        void UpdatePrints(float dt)
        {
            if (prints.Count == 0) return;
            printsTime -= dt;
            if (printsTime <= 0f) { ClearPrints(); return; }
            float age = PrintsLife - printsTime;
            bool show = tool == Tool.Thermo;
            foreach (var (_, mat, appear) in prints)
            {
                float a = show && age >= appear ? Mathf.Clamp01(printsTime / 3f) * 0.95f : 0f;
                mat.SetFloat("_Alpha", Mathf.MoveTowards(mat.GetFloat("_Alpha"), a, dt * 3f));
            }
            if (show && printsOwner != null && age > 1f && AngleTo(prints[prints.Count / 2].go.transform.position) < 40f)
                printsOwner.Seen.Add(Evidence.Prints);
        }

        void ClearPrints()
        {
            foreach (var (go, mat, _) in prints)
            {
                if (go != null) Destroy(go);
                if (mat != null) Destroy(mat);
            }
            prints.Clear();
            printsOwner = null;
        }

        // ---------- фото, защита ----------

        // фото: первый раз за ночь, когда кто-то из бродящих близко и в кадре
        void UpdatePhoto()
        {
            if (photo != null || photoTaking) return;
            foreach (var p in presences)
            {
                var b = p.Body;
                if (b == null || !b.Visible || b.FlatDistance() >= 3.2f || AngleTo(b.transform.position) >= 22f) continue;
                photoTaking = true;
                var kind = p.Def.Kind;
                StartCoroutine(PhotoShare.Capture(tex => { photo = tex; photoTaking = false; nightXp += 25; Trophies.OnPhoto(kind); ui.PhotoFlash(); }));
                return;
            }
        }

        void UpdateProtection(float dt)
        {
            if (candleTime > 0f)
            {
                candleTime -= dt;
                if (candleTime <= 0f) ui.Message(Loc.T("candle_out"), 1.5f);
            }
            ui.SetCandle(candleTime > 0f);
        }

        // ---------- пролог: обучение прямо в первой ночи ----------
        // 1 осмотр → 2 тепловизор из рюкзака → 3 холодное пятно → 4 «тише…» (он просыпается) → 5 соль

        void Step(int n)
        {
            proStep = n;
            proTimer = proIdle = 0f;
            ui.SetInstruction(Loc.T($"pro_{n}"), n, ProSteps);
            if (n > 1) sfx.PlayOneShot(ProceduralAudio.Click(), 0.4f);
        }

        void UpdatePrologue(float dt)
        {
            if (presences.Count == 0) return;
            var p = presences[0];
            proIdle += dt;
            ui.SetCompass(cam.transform.forward, 0f, proStep <= 3 ? YawTo(p.Home) : (float?)null);
            switch (proStep)
            {
                case 2:
                    if (tool == Tool.Thermo) Step(3);
                    break;
                case 3:
                    proTimer = tool == Tool.Thermo && AngleTo(p.Home) < 30f ? proTimer + dt : 0f;
                    if (proTimer > 1.5f) Step(4);
                    if (proIdle > 15f)
                    {
                        proIdle = 0f;
                        ui.Hint(Loc.F("h.Look", Direction(p.Home)));
                    }
                    break;
                case 4:
                case 5:
                    // просыпается, когда игрок замер у её угла; ушла спать, не изгнанная, — снова встанет
                    if (p.Awake || p.Gone) { proTimer = 0f; break; }
                    proTimer += dt;
                    if (proTimer > 3.5f) { Wake(p); proTimer = 0f; }
                    break;
            }
        }

        // ---------- рассвет и поражение ----------

        void Dawn()
        {
            phase = Phase.Dawn;
            ui.SetHidden(false);
            int gone = 0;
            var lines = new List<string>();
            string extra = "";
            foreach (var p in presences)
            {
                if (p.Gone) gone++;
                bool known = p.Met || p.Gone;
                string name = known ? p.Def.Name : "???";
                lines.Add(Loc.F(p.Gone ? "dawn_gone" : "dawn_stayed", name));
                if (known) extra = JoinLines(extra, JournalLine(p.Def, Know.Record(p.Def.Kind, p.Seen, false, true, p.Gone)));
            }
            bool all = presences.Count > 0 && gone == presences.Count;
            string verdict = Loc.T(all ? "all_banished" : "dawn_survived") + "\n" + string.Join("\n", lines);
            if (all && !wrongItemUsed) verdict += "\n" + Loc.T("verdict_clean");
            string supply = inv.Resupply();
            ClearEntities();
            ui.ShowDawn(night, verdict, supply, photo);
            music.Play(Music.Stinger.Dawn, 0.8f);

            // опыт: дожил, изгнал, всех ли, без ошибок, находки; надбавка за ночь растёт до десятой
            int xp = 100 + 20 * Mathf.Min(night, 10) + nightXp + 120 * gone + (all ? 100 : 0) + (all && !wrongItemUsed ? 50 : 0);
            xp = Mathf.RoundToInt(xp * Modifiers.XpFactor(modifier));
            if (dailyMode)
            {
                if (Daily.Complete())
                {
                    xp *= 2;
                    Trophies.OnDaily(Daily.Streak);
                    extra = JoinLines(Loc.F("daily_done", Daily.Streak), extra);
                }
                else extra = JoinLines(Loc.T("daily_again"), extra);
            }
            int rankBefore = Progress.Rank;
            if (all && !wrongItemUsed) Trophies.OnCleanNight();
            Trophies.OnNight(night);
            int unlockedBefore = Know.UnlockedCount;
            bool rankUp = Progress.AddXp(xp) || Progress.Rank > rankBefore;
            bool newPage = Progress.AddSurvivedNight();
            if (Know.UnlockedCount > unlockedBefore) extra = JoinLines(extra, Loc.T("new_unlocked"));
            if (prologue)
            {
                // пролог пройден: дальше обычные ночи
                prologue = false;
                Settings.PrologueDone = true;
                Settings.TutorialSeen = true;
                ui.SetInstruction("", 0, 0);
                extra = JoinLines(Loc.T("pro_dawn"), extra);
            }
            ui.ShowNightProgress(xp, rankUp, newPage, extra);
            ui.SetNextNightVisible(!dailyMode);
        }

        void GameOver()
        {
            phase = Phase.Over;
            foreach (var e in entities) if (e != null) e.gameObject.SetActive(false);
            DestroyStash();
            ui.SetHidden(false);
            ui.SetSecondChance(!revivedThisGame);
            // рекорд — сколько продержался; кто забрал — по имени, если игрок её уже встречал
            float best = Mathf.Max(sessionTime, PlayerPrefs.GetFloat("bestTime", 0f));
            PlayerPrefs.SetFloat("bestTime", best);
            PlayerPrefs.Save();
            string who = hasAttacker && Know.Name(lastAttacker.Kind) ? lastAttacker.Name : "???";
            ui.ShowGameOver(sessionTime, night - 1, best, who, photo);

            // за проигранную ночь — немного опыта за пройденное время (один раз за ночь)
            if (!overXpGiven)
            {
                overXpGiven = true;
                int xp = Mathf.RoundToInt(nightTime / NightSeconds * 60f) + nightXp;
                string journal = "";
                foreach (var p in presences)
                    if (p.Met || p.Gone) journal = JoinLines(journal, JournalLine(p.Def, Know.Record(p.Def.Kind, p.Seen, false, false, p.Gone)));
                ui.ShowNightProgress(xp, Progress.AddXp(xp), false, journal);
            }
        }

        static string JournalLine(EntityDef def, List<string> learned) =>
            learned.Count == 0 ? "" : Loc.F("journal_updated", def.Name, string.Join(", ", learned));
    }
}
