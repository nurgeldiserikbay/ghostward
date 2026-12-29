using UnityEngine;

namespace GhostWard
{
    // Одна сущность. Поведение зависит от вида:
    //  призрак — плывёт и «мерцает», исчезая и возникая ближе;
    //  тень — быстро идёт в темноте, на свету замирает;
    //  албасты — двигается только когда игрок на неё не смотрит;
    //  полтергейст — невидим, кидается вещами, выдаёт себя звуком;
    //  двойник — подходит, только пока игрок поворачивается;
    //  кикимора — ползёт по потолку и падает сверху;
    //  упырь — рывки: замер, бросок, замер;
    //  мара — появляется рядом и сидит; страх растёт, пока на неё смотрят.
    // Остальные ходят по одной из этих повадок (Arch) со своей особенностью:
    //  банши — как призрак, но воет, возникая на новом месте; плакальщица — как призрак, но по полу;
    //  чёрный пёс и гуль — как тень (пса видно только в ночном режиме или тепловизоре);
    //  подменыш, жезтырнак, кицунэ — как албасты; корпу-секу — как упырь; мыстан — как двойник;
    //  домовой — как полтергейст; джинн — кружит вокруг, сужая круги;
    //  русалка — под взглядом уходит «под воду» и всплывает ближе.
    public class Entity : MonoBehaviour
    {
        public enum State { Lurking, Manifest, Attacking, Retreating, Banished }

        const float AttackDistance = 0.65f;

        public EntityDef Def { get; private set; }
        public State Current { get; private set; }
        public bool Alive => Current != State.Banished;
        public bool Visible => Current == State.Manifest && !Def.Invisible;
        public bool Lit { get; set; }
        public float Exposure { get; private set; }
        public float ExposureNeeded => (Def.Kind == EntityKind.Upyr ? 1.9f : 1.2f) * (Weakened ? 0.5f : 1f);
        public bool Weakened { get; set; }          // игрок верно назвал её имя
        public float SpeedMul { get; set; } = 1f;   // затаился — медленнее, зашумел — быстрее
        // Разъярена (ошиблись с именем): не замирает под взглядом. Иначе вблизи, пока на неё смотрят, она стоит
        // и смотрит в ответ — двигается, только когда отвели глаза. Так её можно разглядеть и прогнать.
        public bool Enraged { get; set; }
        // спит в своём углу: отступив, возвращается туда (Game.OnReturnedHome), а не прячется где попало
        public bool GoesHome { get; set; }
        const float HoldDistance = 2.4f;
        public float Seed { get; private set; }

        static readonly int FadeId = Shader.PropertyToID("_Fade");
        static readonly int FlashId = Shader.PropertyToID("_Flash");
        static readonly int DissolveId = Shader.PropertyToID("_Dissolve");
        static readonly int FlipId = Shader.PropertyToID("_Flip");
        static readonly int WorldId = Shader.PropertyToID("_World");
        static readonly int DimId = Shader.PropertyToID("_Dim");
        static readonly int AlphaId = Shader.PropertyToID("_Alpha");

        GameObject shadow;
        Material shadowMat;
        float blink;   // призраки иногда «моргают»: исчезают на долю секунды

        Game game;
        Camera cam;
        Material mat;
        MeshRenderer rend;
        AudioSource voice;
        ParticleSystem sparks;
        float stateTime, speed, flash, fade, nextEvent, lurkTime, phaseTime;
        int throwsLeft;
        bool dashing, dropped;
        float orbit, watchedTime;
        float shiftTime, shiftMax;
        float flickerTime, flickerHold;   // помехи камеры (игрок идёт): фигура пропадает урывками
        bool flickerOff;

        // камера «барахлит»: несколько долей секунды фигура то есть, то нет
        public void Flicker(float seconds) => flickerTime = Mathf.Max(flickerTime, seconds);  // игрок пошёл: фигура рассыпается и переносится   // джинн: угол на круге; русалка: сколько на неё уже смотрят
        Vector3 baseScale;

        // повадка, по которой ходит сущность
        public static EntityKind ArchOf(EntityKind k) => k switch
        {
            EntityKind.Banshee or EntityKind.Llorona or EntityKind.Tunda or EntityKind.Pontianak or EntityKind.Karakoncolos
                => EntityKind.Ghost,
            EntityKind.BlackDog or EntityKind.Ghoul or EntityKind.Cucuy or EntityKind.ZhalmauyzKempir or EntityKind.BabaYaga
                => EntityKind.Shade,
            EntityKind.Changeling or EntityKind.Zheztyrnak or EntityKind.Kitsune or EntityKind.Aswang or EntityKind.Shurale
                => EntityKind.Albasty,
            EntityKind.CorpoSeco or EntityKind.Chupacabra or EntityKind.MulaSemCabeca or EntityKind.Jiangshi
                or EntityKind.Abaasy or EntityKind.Strigoi => EntityKind.Upyr,
            EntityKind.MystanKempir => EntityKind.Double,
            EntityKind.Domovoi or EntityKind.BellWitch => EntityKind.Poltergeist,
            EntityKind.Lechuza => EntityKind.Kikimora,
            EntityKind.Kuchisake => EntityKind.Mara,
            EntityKind.Penanggalan or EntityKind.Ubyr => EntityKind.Jinn,
            EntityKind.BloodyMary or EntityKind.Vodyanoy => EntityKind.Rusalka,
            _ => k
        };

        EntityKind Arch => ArchOf(Def.Kind);

        // Облик: фотореалистичная картинка Resources/Entities/<Kind> (шейдер EntityPhoto с эффектами плёнки),
        // а пока её нет — процедурный силуэт. У новых видов без своего силуэта — похожий из первых двадцати.
        public static Material CreateMaterial(EntityDef def, float seed)
        {
            var picture = Picture(def.Kind);
            if (picture != null)
            {
                var pm = new Material(Shader.Find("GhostWard/EntityPhoto"));
                pm.SetTexture("_MainTex", picture);
                // PNG с прозрачностью — фон уже вырезан; иначе вырезаем почти чистый чёрный
                pm.SetFloat("_Key", UnityEngine.Experimental.Rendering.GraphicsFormatUtility.HasAlphaChannel(picture.graphicsFormat) ? 0f : 1f);
                pm.SetColor("_Color", def.Accent);
                pm.SetFloat("_Seed", seed);
                var box = FigureOf(def).Box;
                pm.SetVector("_Crop", new Vector4(box.x, box.y, box.width, box.height));
                // рельеф: глубина картинки (нейросеть, заранее в редакторе) — в мире фигура объёмная
                var relief = Relief(def.Kind);
                if (relief != null)
                {
                    pm.SetTexture("_ReliefTex", relief);
                    pm.SetFloat("_Relief", Mathf.Clamp(def.Height * 0.2f, 0.15f, 0.4f));
                }
                return pm;
            }

            var m = new Material(Shader.Find("GhostWard/Entity"));
            m.SetColor("_Body", def.Body);
            m.SetColor("_Color", def.Accent);
            m.SetFloat("_Shape", Silhouette(def.Kind));
            m.SetFloat("_Seed", seed);
            return m;
        }

        // ---------- рост и рамка фигуры ----------
        // Рост сущности (Def.Height) — от ступней до макушки. На картинке вокруг фигуры бывают пустые поля,
        // поэтому в мире квад обтягивает саму фигуру (рамка по прозрачности, поля 3% по бокам и сверху):
        // тогда рост на экране настоящий, а ступни — ровно по нижнему краю квада, на полу.
        public struct Figure
        {
            public Rect Box;       // рамка фигуры в картинке, uv 0..1
            public Vector2 Size;   // размер квада в мире, м
            public float Feet;     // от середины квада до ступней, м
        }

        static readonly System.Collections.Generic.Dictionary<EntityKind, Figure> Figures = new();

        public static Figure FigureOf(EntityDef def)
        {
            if (Figures.TryGetValue(def.Kind, out var f)) return f;
            var box = new Rect(0f, 0f, 1f, 1f);
            float aspect = 0.8f;
            var pic = Picture(def.Kind);
            if (pic != null)
            {
                if (TryFigureBox(pic, out var found)) box = found;
                aspect = box.width * pic.width / Mathf.Max(box.height * pic.height, 1f);
            }
            float h = def.Height;
            f = new Figure { Box = box, Size = new Vector2(h * Mathf.Clamp(aspect, 0.25f, 2.5f), h), Feet = h * 0.5f };
            Figures[def.Kind] = f;
            return f;
        }

        // где на картинке есть фигура: непрозрачное (или не чёрное, если фона-прозрачности нет)
        static bool TryFigureBox(Texture2D pic, out Rect box)
        {
            box = default;
            if (!pic.isReadable) return false;
            Color32[] px;
            try { px = pic.GetPixels32(); }
            catch (System.Exception) { return false; }
            int w = pic.width, h = pic.height;
            bool alpha = UnityEngine.Experimental.Rendering.GraphicsFormatUtility.HasAlphaChannel(pic.graphicsFormat);
            int x0 = w, x1 = -1, y0 = h, y1 = -1;
            for (int y = 0; y < h; y += 2)
                for (int x = 0; x < w; x += 2)
                {
                    var c = px[y * w + x];
                    bool on = alpha ? c.a > 90 : Mathf.Max(c.r, Mathf.Max(c.g, c.b)) > 13;
                    if (!on) continue;
                    if (x < x0) x0 = x;
                    if (x > x1) x1 = x;
                    if (y < y0) y0 = y;
                    if (y > y1) y1 = y;
                }
            if (x1 < x0 || y1 < y0) return false;
            float bx = (float)x0 / w, bw = (float)(x1 + 2 - x0) / w;
            float by = (float)y0 / h, bh = (float)(y1 + 2 - y0) / h;
            // поля: по бокам и сверху, снизу нет — ступни на краю
            float padX = bw * 0.03f, padTop = bh * 0.03f;
            bx = Mathf.Max(0f, bx - padX);
            bw = Mathf.Min(1f - bx, bw + padX * 2f);
            bh = Mathf.Min(1f - by, bh + padTop);
            box = new Rect(bx, by, bw, bh);
            return bw > 0.05f && bh > 0.05f;
        }

        // ---------- рельеф ----------
        // Глубина картинки сущности: Resources/EntityDepth/<Kind>.png (белое — ближе к игроку), считается
        // в редакторе нейросетью глубины (DepthTools.EntityDepth). Есть глубина — фигура рисуется сеткой
        // (ReliefMesh), у которой шейдер выдвигает ближние части тела; нет — обычный плоский квад.
        static readonly System.Collections.Generic.Dictionary<EntityKind, Texture2D> Reliefs = new();

        public static Texture2D Relief(EntityKind k)
        {
            if (!Reliefs.TryGetValue(k, out var tex))
                Reliefs[k] = tex = Resources.Load<Texture2D>("EntityDepth/" + k);
            return tex;
        }

        static Mesh reliefMesh;

        // сетка 40×60 на месте квада (−0.5…0.5, uv 0…1, лицом к −Z — как Unity Quad)
        public static Mesh ReliefMesh
        {
            get
            {
                if (reliefMesh != null) return reliefMesh;
                const int nx = 40, ny = 60;
                var v = new Vector3[(nx + 1) * (ny + 1)];
                var uv = new Vector2[v.Length];
                for (int y = 0; y <= ny; y++)
                    for (int x = 0; x <= nx; x++)
                    {
                        int i = y * (nx + 1) + x;
                        uv[i] = new Vector2((float)x / nx, (float)y / ny);
                        v[i] = new Vector3(uv[i].x - 0.5f, uv[i].y - 0.5f, 0f);
                    }
                var t = new int[nx * ny * 6];
                int k = 0;
                for (int y = 0; y < ny; y++)
                    for (int x = 0; x < nx; x++)
                    {
                        int a = y * (nx + 1) + x, b = a + 1, c = a + nx + 1, d = c + 1;
                        t[k++] = a; t[k++] = c; t[k++] = b;
                        t[k++] = b; t[k++] = c; t[k++] = d;
                    }
                reliefMesh = new Mesh { name = "Relief", vertices = v, uv = uv, triangles = t };
                reliefMesh.RecalculateNormals();
                // рельеф выдвигается к игроку — границы с запасом, чтобы камера не отсекала фигуру
                reliefMesh.bounds = new Bounds(Vector3.zero, new Vector3(1f, 1f, 2f));
                return reliefMesh;
            }
        }

        // объёмная сетка вместо плоского квада, если у картинки есть глубина
        public static void UseRelief(GameObject go, EntityDef def)
        {
            if (Picture(def.Kind) != null && Relief(def.Kind) != null)
                go.GetComponent<MeshFilter>().sharedMesh = ReliefMesh;
        }

        static readonly System.Collections.Generic.Dictionary<EntityKind, Texture2D> Pictures = new();

        public static Texture2D Picture(EntityKind k)
        {
            if (!Pictures.TryGetValue(k, out var tex))
                Pictures[k] = tex = Resources.Load<Texture2D>("Entities/" + k);
            return tex;
        }

        // номер процедурного силуэта (у албасты и полтергейста переставлены относительно EntityKind)
        static int Silhouette(EntityKind k) => k switch
        {
            EntityKind.Albasty => 3,
            EntityKind.Poltergeist => 2,
            EntityKind.Lechuza => 5,
            EntityKind.Pontianak => 12,
            EntityKind.BabaYaga => 18,
            EntityKind.Shurale => 1,
            EntityKind.Cucuy => 1,
            EntityKind.Kuchisake => 3,
            EntityKind.BloodyMary => 14,
            EntityKind.Ubyr => 19,
            EntityKind.Chupacabra => 15,
            EntityKind.Jiangshi => 17,
            EntityKind.Strigoi => 6,
            EntityKind.Karakoncolos => 9,
            EntityKind.Tunda => 0,
            EntityKind.Aswang => 15,
            EntityKind.Vodyanoy => 9,
            EntityKind.Abaasy => 6,
            EntityKind.MulaSemCabeca => 11,
            EntityKind.Penanggalan => 8,
            EntityKind.BellWitch => 14,
            EntityKind.ZhalmauyzKempir => 18,
            _ => (int)k
        };

        public static Entity Create(EntityDef def, Vector3 position, Camera cam, Game game, float aggression, float lurk = -1f)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Quad);
            go.name = def.Name;
            Destroy(go.GetComponent<Collider>());
            go.transform.position = position;
            var figure = FigureOf(def);
            go.transform.localScale = new Vector3(figure.Size.x, figure.Size.y, 1f);
            UseRelief(go, def);

            var e = go.AddComponent<Entity>();
            e.Def = def;
            e.cam = cam;
            e.game = game;
            e.baseScale = go.transform.localScale;
            e.Seed = Random.value * 10f;
            float raw = def.Kind switch
            {
                EntityKind.Ghost => 0.28f,
                EntityKind.Shade => 0.55f,
                EntityKind.Albasty => 0.7f,
                EntityKind.Double => 1.4f,
                EntityKind.Kikimora => 0.45f,
                EntityKind.Upyr => 2.2f,
                EntityKind.Banshee => 0.22f,
                EntityKind.Llorona => 0.35f,
                EntityKind.BlackDog => 0.75f,
                EntityKind.Ghoul => 0.6f,
                EntityKind.Changeling => 0.8f,
                EntityKind.Zheztyrnak => 1.25f,
                EntityKind.Kitsune => 1.1f,
                EntityKind.CorpoSeco => 1.9f,
                EntityKind.MystanKempir => 1.2f,
                EntityKind.Jinn => 0.35f,
                EntityKind.Rusalka => 0.4f,
                EntityKind.Lechuza => 0.55f,
                EntityKind.Pontianak => 0.3f,
                EntityKind.BabaYaga => 0.5f,
                EntityKind.Shurale => 1.3f,
                EntityKind.Cucuy => 0.65f,
                EntityKind.BloodyMary => 0.45f,
                EntityKind.Ubyr => 0.45f,
                EntityKind.Chupacabra => 2.4f,
                EntityKind.Jiangshi => 1.6f,
                EntityKind.Strigoi => 2.0f,
                EntityKind.Karakoncolos => 0.3f,
                EntityKind.Tunda => 0.32f,
                EntityKind.Aswang => 1.15f,
                EntityKind.Vodyanoy => 0.38f,
                EntityKind.Abaasy => 1.8f,
                EntityKind.MulaSemCabeca => 2.6f,
                EntityKind.Penanggalan => 0.5f,
                EntityKind.ZhalmauyzKempir => 0.55f,
                _ => 0f
            };
            e.speed = aggression * CalmSpeed(raw);

            e.mat = CreateMaterial(def, e.Seed);
            e.mat.SetFloat(FadeId, 0f);
            e.mat.SetFloat(WorldId, 1f);   // в мире — та же «камера», что и комната

            // тень на полу под ногами
            if (def.Stance == Stance.Floor || Game.IsDrifter(def))   // и под парящим призраком — тень на полу
            {
                e.shadow = GameObject.CreatePrimitive(PrimitiveType.Quad);
                e.shadow.name = "Shadow";
                Destroy(e.shadow.GetComponent<Collider>());
                e.shadow.transform.localScale = new Vector3(Mathf.Max(figure.Size.x * 0.95f, def.Height * 0.45f), def.Height * 0.32f, 1f);
                e.shadowMat = new Material(Shader.Find("GhostWard/Shadow"));
                var sr = e.shadow.GetComponent<MeshRenderer>();
                sr.sharedMaterial = e.shadowMat;
                sr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            }
            e.mat.SetFloat(FlipId, ArchOf(def.Kind) == EntityKind.Kikimora ? 1f : 0f);
            e.rend = go.GetComponent<MeshRenderer>();
            e.rend.sharedMaterial = e.mat;
            e.rend.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            e.rend.receiveShadows = false;
            e.rend.enabled = false;

            e.voice = go.AddComponent<AudioSource>();
            e.voice.spatialBlend = 1f;
            e.voice.rolloffMode = AudioRolloffMode.Linear;
            e.voice.minDistance = 0.7f;
            e.voice.maxDistance = 9f;
            e.voice.dopplerLevel = 0f;
            e.voice.volume = Settings.Sfx;
            e.voice.clip = EntitySounds.Loop(def.Kind);
            if (e.voice.clip != null)
            {
                e.voice.loop = true;
                e.voice.time = Random.Range(0f, 2f);
                e.voice.Play();
            }

            e.sparks = Effects.CreateSparks(go.transform, def.Accent);
            // мара не подкрадывается — она просто оказывается рядом
            e.Lurk(lurk > 0f ? lurk : ArchOf(def.Kind) == EntityKind.Mara ? Random.Range(2f, 3f) : Random.Range(4f, 7f));
            return e;
        }

        // Скорость из таблицы (0.22…2.6 м/с) сжимается в спокойный диапазон 0.26…0.6 м/с: характер сущности —
        // в повадках (рывки, прыжки за спину, потолок), а не в беге. Быстрее человека не ходит никто.
        static float CalmSpeed(float raw) => raw <= 0f ? 0f : 0.22f + 0.38f * Mathf.Clamp01(raw / 2.6f);

        // ---------- состояния ----------

        void Lurk(float seconds)
        {
            SetState(State.Lurking);
            lurkTime = seconds;
            rend.enabled = false;
            fade = 0f;
            dropped = false;
            nextEvent = Random.Range(0.5f, 1.5f);
            if (Arch == EntityKind.Kikimora) mat.SetFloat(FlipId, 1f);
        }

        void SetState(State s)
        {
            Current = s;
            stateTime = 0f;
        }

        void Update()
        {
            float dt = Time.deltaTime;
            stateTime += dt;
            flash = Mathf.MoveTowards(flash, 0f, dt * 3f);

            if (shiftTime > 0f)
            {
                shiftTime -= dt;
                mat.SetFloat(DissolveId, 1f - Mathf.Clamp01(shiftTime / 0.45f));
                if (shiftTime > 0f) return;
                mat.SetFloat(DissolveId, 0f);
                transform.localScale = baseScale;
                Relocate(60f, shiftMax);
                return;
            }

            switch (Current)
            {
                case State.Lurking: TickLurking(); break;
                case State.Manifest: TickManifest(dt); break;
                case State.Attacking: TickAttacking(); break;
                case State.Retreating:
                    // после нападения надолго затихает: удар — событие, а не цикл каждые пять секунд.
                    // Видимая (отогнали) — тает 1.5 с, а не пропадает в один кадр
                    if (rend.enabled && fade > 0f) { fade = Mathf.MoveTowards(fade, 0f, dt / 1.5f); break; }
                    if (stateTime > 0.3f)
                    {
                        if (GoesHome)
                        {
                            GoesHome = false;
                            game.OnReturnedHome(this);
                            Destroy(gameObject);
                        }
                        else Relocate(100f, -1f, lurk: Random.Range(12f, 20f));
                    }
                    break;
                case State.Banished:
                    // изгнана: медленно бледнеет и поднимается, как дым, — без рассыпания на пиксели
                    fade = Mathf.Clamp01(1f - stateTime / 2.4f);
                    transform.position += Vector3.up * dt * 0.12f;
                    voice.volume = Mathf.Max(0f, 1f - stateTime * 0.6f) * Settings.Sfx;
                    if (stateTime > 2.6f) Destroy(gameObject);
                    break;
            }

            if (Current != State.Banished) Exposure = Mathf.MoveTowards(Exposure, 0f, dt * (Lit ? 0f : 0.2f));   // соскользнул луч — прогресс тает медленно
            mat.SetFloat(FlashId, flash);
            if (flickerTime > 0f)
            {
                flickerTime -= dt;
                flickerHold -= dt;
                if (flickerHold <= 0f)
                {
                    flickerOff = !flickerOff && Random.value < 0.6f;
                    flickerHold = Random.Range(0.04f, 0.11f);
                }
            }
            else flickerOff = false;
            mat.SetFloat(FadeId, flickerOff ? fade * 0.08f : fade);
            // вдали — темнее, как в настоящей комнате
            mat.SetFloat(DimId, Mathf.Lerp(1f, 0.55f, Mathf.InverseLerp(1.5f, 6f, FlatDistance())));
        }

        void TickLurking()
        {
            // в засаде сущность только слышна
            nextEvent -= Time.deltaTime;
            if (nextEvent <= 0f)
            {
                nextEvent = Random.Range(3.5f, 6f);   // редкий звук из темноты, а не сирена
                var call = EntitySounds.Call(Def.Kind);
                if (call != null) voice.PlayOneShot(call, 0.85f);
            }
            if (stateTime < lurkTime) return;

            SetState(State.Manifest);
            nextEvent = Arch switch
            {
                EntityKind.Poltergeist => Random.Range(5f, 8f),
                EntityKind.Mara => 22f,                 // столько она сидит, прежде чем напасть
                _ => Random.Range(5f, 8f)
            };
            throwsLeft = 3;
            phaseTime = Random.Range(1f, 2f);
            rend.enabled = !Def.Invisible;
            watchedTime = 0f;
            game.OnManifest(this);
        }

        void TickManifest(float dt)
        {
            // чёрного пса видно только в ночном режиме или тепловизоре — иначе едва заметная тень
            // видимых лишь во тьме (улика «ночная камера») без неё едва видно
            float maxFade = Def.Kind == EntityKind.BlackDog && !game.SeesHidden ? 0.12f : game.DimFor(Def) ? 0.45f : 1f;
            if (!Def.Invisible) fade = Mathf.MoveTowards(fade, maxFade, dt * (Arch == EntityKind.Mara ? 3f : 1f));
            bool watched = game.IsInView(transform.position);

            // фонарь жжёт тех, кто боится света, и останавливает их
            if (Lit && Def.Bane == ItemKind.Lantern) { Burn(dt); dashing = false; return; }

            if (Arch == EntityKind.Jinn) { TickJinn(dt); return; }
            if (Arch == EntityKind.Rusalka) { TickRusalka(dt, watched); return; }

            switch (Arch)
            {
                case EntityKind.Ghost:
                    Approach(speed);
                    // медленно плывёт из стороны в сторону
                    var toCam = cam.transform.position - transform.position;
                    toCam.y = 0f;
                    if (toCam.sqrMagnitude > 1e-4f)
                        transform.position += Vector3.Cross(Vector3.up, toCam.normalized) * (Mathf.Sin(Time.time * 0.45f + Seed) * 0.5f * dt * SpeedMul);
                    // и иногда «моргает» — пропадает на миг
                    if (blink > 0f) { blink -= dt; fade = Mathf.MoveTowards(fade, 0f, dt * 10f); }
                    else if (Random.value < dt * 0.04f) blink = Random.Range(0.08f, 0.15f);
                    // переставляется ближе только пока на неё не смотрят: под взглядом она стоит.
                    // Уходит медленно — тает 2.5 с, а не исчезает на глазах
                    if (!watched) nextEvent -= dt;
                    if (nextEvent < 2.5f) fade = Mathf.Min(fade, Mathf.Clamp01(nextEvent / 2.5f));
                    if (nextEvent <= 0f)
                    {
                        // «моргнул» — и стоит почти там же, но ближе: не прыгает по всей комнате
                        transform.position = game.NearbyPosition(Def, transform.position, 0.85f);
                        fade = 0f;
                        nextEvent = Random.Range(16f, 26f);
                        // банши воет, возникнув на новом месте
                        if (Def.Kind == EntityKind.Banshee) { voice.PlayOneShot(EntitySounds.Special(Def.Kind), 1f); game.OnWail(this); }
                    }
                    break;

                case EntityKind.Shade:
                    Approach(speed);
                    break;

                case EntityKind.Albasty:
                    if (!watched)
                    {
                        Approach(speed);
                        nextEvent -= dt;
                        // прыжок за спину — редко и только издалека, иначе её не поймать взглядом
                        if (nextEvent <= 0f && FlatDistance() > 3f)
                        {
                            Relocate(140f, FlatDistance() * 0.8f, keepState: true);
                            nextEvent = Random.Range(40f, 60f);
                            var jump = EntitySounds.Special(Def.Kind);   // кицунэ кричит, оказавшись за спиной
                            if (jump != null) voice.PlayOneShot(jump, 1f);
                        }
                    }
                    else if (Random.value < 0.04f) transform.position += Jitter(0.03f);
                    break;

                case EntityKind.Poltergeist:
                    nextEvent -= dt * SpeedMul;
                    if (nextEvent > 0f) break;
                    if (throwsLeft-- > 0)
                    {
                        voice.PlayOneShot(EntitySounds.Special(Def.Kind) ?? ProceduralAudio.Crash(), 1f);
                        game.OnThrow(this);
                        nextEvent = Random.Range(7f, 11f);
                    }
                    else
                    {
                        game.OnAttack(this);
                        Relocate(60f, -1f, keepState: true);
                        throwsLeft = 3;
                        nextEvent = Random.Range(12f, 18f);
                    }
                    break;

                case EntityKind.Double:
                    // повторяет движения игрока: идёт, только пока тот поворачивается
                    float turn = Mathf.Clamp01(game.TurnSpeed / 60f);
                    if (turn > 0.05f) Approach(speed * turn);
                    if (Random.value < 0.002f) voice.PlayOneShot(EntitySounds.Call(Def.Kind) ?? ProceduralAudio.Laugh(), 0.5f);
                    break;

                case EntityKind.Kikimora:
                    if (!dropped)
                    {
                        Approach(speed);
                        nextEvent -= dt;
                        if (nextEvent <= 0f) { voice.PlayOneShot(EntitySounds.Call(Def.Kind) ?? ProceduralAudio.Scrape(), 0.8f); nextEvent = Random.Range(2f, 4f); }
                        if (FlatDistance() < 1.4f)
                        {
                            // падает с потолка прямо перед игроком
                            dropped = true;
                            phaseTime = 0.9f;
                            mat.SetFloat(FlipId, 0f);
                            flash = 0.6f;
                            voice.PlayOneShot(EntitySounds.Attack(Def.Kind), 0.5f);
                        }
                    }
                    else
                    {
                        var p = transform.position;
                        p.y = Mathf.MoveTowards(p.y, game.Floor + FigureOf(Def).Feet, dt * 6f);   // падает на пол перед игроком
                        transform.position = p;
                        phaseTime -= dt;
                        if (phaseTime <= 0f) Approach(speed * 2f);
                    }
                    break;

                case EntityKind.Upyr:
                    phaseTime -= dt;
                    if (phaseTime <= 0f)
                    {
                        dashing = !dashing;
                        phaseTime = dashing ? 0.5f : Random.Range(1.2f, 2.2f);
                        if (dashing)
                        {
                            flash = 0.3f;
                            var snap = EntitySounds.Special(Def.Kind);   // корпу-секу: хруст сухих костей
                            if (snap != null) voice.PlayOneShot(snap, 0.9f);
                        }
                    }
                    if (dashing) Approach(speed * 3f);   // короткий рывок и долгая неподвижность
                    break;

                case EntityKind.Mara:
                    nextEvent -= dt;
                    if (watched && Random.value < 0.03f) transform.position += Jitter(0.02f);
                    if (nextEvent <= 0f) { Strike(); return; }
                    break;
            }

            if (Arch is EntityKind.Poltergeist or EntityKind.Mara) return;
            if (FlatDistance() < AttackDistance && !(Arch == EntityKind.Albasty && watched)) Strike();
        }

        // джинн: вихрь кружит вокруг игрока, с каждым кругом ближе
        void TickJinn(float dt)
        {
            var c = cam.transform.position;
            var off = transform.position - c;
            float r = new Vector2(off.x, off.z).magnitude;
            // угол берём из текущего места: после отступления джинн продолжает круг оттуда, где оказался
            orbit = Mathf.Atan2(off.x, off.z) * Mathf.Rad2Deg + dt * (35f + 30f / Mathf.Max(r, 0.5f)) * SpeedMul;
            r = Mathf.Max(0f, r - speed * SpeedMul * dt);
            var p = c + Quaternion.Euler(0f, orbit, 0f) * Vector3.forward * r;
            p.y = game.HoverY(Def, Mathf.Lerp(transform.position.y, c.y + Mathf.Sin(Time.time * 1.7f + Seed) * 0.25f, dt * 2f));
            transform.position = p;
            nextEvent -= dt;
            if (nextEvent <= 0f) { voice.PlayOneShot(EntitySounds.Special(Def.Kind), 0.9f); nextEvent = Random.Range(4f, 7f); }
            if (FlatDistance() < AttackDistance) Strike();
        }

        // русалка: под долгим взглядом уходит «под воду» и всплывает ближе, с другой стороны
        void TickRusalka(float dt, bool watched)
        {
            watchedTime = watched ? watchedTime + dt : Mathf.Max(0f, watchedTime - dt);
            if (watchedTime > 10f)
            {
                fade = Mathf.MoveTowards(fade, 0f, dt * 0.6f);   // медленно уходит «под воду»
                if (fade <= 0.01f)
                {
                    voice.PlayOneShot(EntitySounds.Special(Def.Kind), 0.9f);
                    Relocate(70f, Mathf.Max(1.0f, FlatDistance() * 0.7f), keepState: true);
                    watchedTime = 0f;
                }
                return;
            }
            Approach(speed);
            if (FlatDistance() < AttackDistance) Strike();
        }

        // дрожь на месте: у стоящих на полу — без вертикали, иначе фигура и тень «уплывают» с пола
        Vector3 Jitter(float r)
        {
            var j = Random.insideUnitSphere * r;
            if (Planar) j.y = 0f;
            return j;
        }

        void Burn(float dt)
        {
            Exposure += dt;
            flash = Mathf.Max(flash, 0.25f + 0.25f * Mathf.Sin(Time.time * 40f));
        }

        void Strike()
        {
            SetState(State.Attacking);
            rend.enabled = true;
            fade = 1f;
            flash = 0.8f;
            mat.SetFloat(FlipId, 0f);
            voice.PlayOneShot(EntitySounds.Attack(Def.Kind), 1f);
            game.OnAttack(this);
        }

        void TickAttacking()
        {
            // бросок в лицо
            var target = cam.transform.position + cam.transform.forward * 0.42f;
            transform.position = Vector3.Lerp(transform.position, target, Time.deltaTime * 14f);
            transform.localScale = baseScale * (1f + stateTime * 0.6f);
            if (stateTime > 0.7f)
            {
                transform.localScale = baseScale;
                rend.enabled = false;
                SetState(State.Retreating);
            }
        }

        void LateUpdate()
        {
            // фигура стоит вертикально, как человек, и поворачивается к игроку только вокруг себя:
            // вблизи видно половину тела, наклонил телефон — видишь ноги или голову, а не «плакат», который
            // наклоняется вслед за взглядом
            var dir = transform.position - cam.transform.position;
            dir.y = 0f;
            if (dir.sqrMagnitude > 1e-4f) transform.rotation = Quaternion.LookRotation(dir, Vector3.up);
            if (shadow != null)
            {
                var p = transform.position;
                p.y = game.Floor + 0.01f;   // тень всегда на полу, даже под парящим
                shadow.transform.position = p;
                shadow.transform.rotation = Quaternion.Euler(90f, Mathf.Atan2(dir.x, dir.z) * Mathf.Rad2Deg, 0f);
                bool visible = rend.enabled && Current is not (State.Attacking or State.Banished) && !(Arch == EntityKind.Kikimora && !dropped);
                shadowMat.SetFloat(AlphaId, visible ? fade * 0.55f : 0f);
            }
        }

        // ---------- движение ----------

        // по полу и по потолку — без вертикального движения, по воздуху — плавно к лицу
        // призраки тоже: парят над полом на одной высоте и не поднимаются к лицу
        bool Planar => Def.Stance == Stance.Floor || Game.IsDrifter(Def) || Arch == EntityKind.Kikimora && !dropped;

        void Approach(float v)
        {
            // вблизи под взглядом стоит и смотрит — подходит, только когда отвели глаза
            if (!Enraged && FlatDistance() < HoldDistance && game.IsInView(transform.position)) return;
            var dir = cam.transform.position - transform.position;
            dir.y = Planar ? 0f : dir.y * 0.4f;
            var step = dir.normalized * (v * SpeedMul * Time.deltaTime);
            if (Arch != EntityKind.Upyr)
            {
                var side = Vector3.Cross(Vector3.up, dir.normalized);
                step += side * (Mathf.Sin(Time.time * 1.3f + Seed) * 0.15f * Time.deltaTime);
            }
            transform.position += step;
            // летающие не уходят в пол и не упираются в потолок
            if (!Planar)
            {
                var p = transform.position;
                p.y = game.HoverY(Def, p.y);
                transform.position = p;
            }
        }

        // переставить в тёмное место комнаты не ближе minAngle к направлению взгляда
        void Relocate(float minAngle, float maxDist, bool keepState = false, float lurk = -1f)
        {
            transform.position = game.PickPosition(Def, minAngle, maxDist);
            if (keepState) { fade = 0f; return; }
            Lurk(lurk > 0f ? lurk : Random.Range(6f, 10f));
        }

        public float FlatDistance()
        {
            var d = transform.position - cam.transform.position;
            d.y *= 0.4f;
            return d.magnitude;
        }

        // ---------- реакция на предметы ----------

        public void Banish()
        {
            if (!Alive) return;
            rend.enabled = true;
            fade = 1f;
            flash = 1f;
            sparks.Emit(40);
            AudioSource.PlayClipAtPoint(ProceduralAudio.Banish(), transform.position, Settings.Sfx);
            SetState(State.Banished);
        }

        // неверный предмет: сущность злится и становится быстрее
        public void Provoke()
        {
            if (!Alive) return;
            speed *= 1.35f;
            flash = 0.7f;
            sparks.Emit(8);
            voice.PlayOneShot(EntitySounds.Call(Def.Kind) ?? ProceduralAudio.Laugh(), 0.9f);
            if (Arch is EntityKind.Poltergeist or EntityKind.Mara) nextEvent = Mathf.Min(nextEvent, 1.5f);
        }

        public void Vanish() => Destroy(gameObject);

        // игрок пошёл (режим гироскопа): видимая фигура рассыпается и через несколько секунд ждёт в другом месте,
        // не дальше maxDist (-1 — где угодно); затаившуюся не трогаем
        public void Shift(float maxDist)
        {
            if (!Alive || shiftTime > 0f || !rend.enabled) return;
            shiftTime = 0.45f;
            shiftMax = maxDist;
            voice.PlayOneShot(EntitySounds.Call(Def.Kind) ?? ProceduralAudio.Laugh(), 0.5f);
        }

        // «второй шанс»: сущность отступает и снова прячется
        public void Repel()
        {
            if (!Alive) return;
            transform.localScale = baseScale;
            SetState(State.Retreating);   // тает в Retreating, потом прячется
        }

        void OnDestroy()
        {
            if (shadow != null) Destroy(shadow);
            if (shadowMat != null) Destroy(shadowMat);
            if (mat != null) Destroy(mat);
        }
    }
}
