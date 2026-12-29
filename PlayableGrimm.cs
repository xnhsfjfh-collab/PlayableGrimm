using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using GlobalEnums;
using HutongGames.PlayMaker;
using Modding;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace PlayableGrimm
{
    public class PlayableGrimm : Mod, ITogglableMod
    {
        private const string PreloadScene = "GG_Grimm";
        private const string PreloadPath = "Grimm Scene/Grimm Boss";

        internal static PlayableGrimm Instance;

        // Templates survive Unload/Initialize cycles (preloads are not repeated on re-enable).
        internal static GameObject GrimmTemplate;
        internal static GameObject BatTemplate;
        internal static bool SpriteFacesRight = true;
        internal static Vector2 BodyOffset = Vector2.zero;
        internal static Vector2 BodySize = new Vector2(1.2f, 3f);

        private static GameObject holder;
        private GameObject managerObject;

        public PlayableGrimm() : base("PlayableGrimm") { }

        public override string GetVersion() => "1.0.0";

        public override List<(string, string)> GetPreloadNames()
        {
            return new List<(string, string)> { (PreloadScene, PreloadPath) };
        }

        public override void Initialize(Dictionary<string, Dictionary<string, GameObject>> preloadedObjects)
        {
            Instance = this;

            if (GrimmTemplate == null)
            {
                Dictionary<string, GameObject> scene;
                GameObject prefab;
                if (preloadedObjects != null
                    && preloadedObjects.TryGetValue(PreloadScene, out scene)
                    && scene.TryGetValue(PreloadPath, out prefab)
                    && prefab != null)
                {
                    BuildTemplates(prefab);
                }
                else
                {
                    LogError("Could not preload '" + PreloadPath + "'. The mod will stay inactive.");
                    return;
                }
            }

            managerObject = new GameObject("PlayableGrimm Manager");
            UnityEngine.Object.DontDestroyOnLoad(managerObject);
            managerObject.AddComponent<GrimmManager>();

            ModHooks.TakeHealthHook += OnTakeHealth;
            ModHooks.TakeDamageHook += OnTakeDamage;
        }

        public void Unload()
        {
            ModHooks.TakeHealthHook -= OnTakeHealth;
            ModHooks.TakeDamageHook -= OnTakeDamage;

            if (managerObject != null)
            {
                managerObject.GetComponent<GrimmManager>().Shutdown();
                UnityEngine.Object.Destroy(managerObject);
                managerObject = null;
            }
        }

        private int OnTakeHealth(int damage)
        {
            return GrimmManager.Protecting ? 0 : damage;
        }

        private int OnTakeDamage(ref int hazardType, int damage)
        {
            return GrimmManager.Protecting ? 0 : damage;
        }

        // ------------------------------------------------------------------ Templates

        private void BuildTemplates(GameObject prefab)
        {
            // Children of an inactive holder never run Awake, so they can be stripped safely.
            holder = new GameObject("PlayableGrimm Templates");
            holder.SetActive(false);
            UnityEngine.Object.DontDestroyOnLoad(holder);

            GameObject grimm = UnityEngine.Object.Instantiate(prefab, holder.transform);
            grimm.name = "Player Grimm";

            // Harvest data from the FSMs BEFORE removing them.
            GameObject batPrefab = HarvestFsmData(grimm);

            BoxCollider2D box = grimm.GetComponent<BoxCollider2D>();
            if (box != null && box.size.x > 0.1f && box.size.y > 0.1f)
            {
                Vector3 s = grimm.transform.localScale;
                BodySize = new Vector2(box.size.x * Mathf.Abs(s.x), box.size.y * Mathf.Abs(s.y));
                BodyOffset = new Vector2(0f, box.offset.y * Mathf.Abs(s.y));
            }

            Strip(grimm);
            foreach (Transform child in grimm.transform)
                child.gameObject.SetActive(false);
            GrimmTemplate = grimm;

            if (batPrefab != null)
            {
                BatTemplate = UnityEngine.Object.Instantiate(batPrefab, holder.transform);
                BatTemplate.name = "Player Firebat";
                Strip(BatTemplate);
            }
            else
            {
                LogWarn("Firebat prefab not found; a simple fallback projectile will be used.");
            }
        }

        private GameObject HarvestFsmData(GameObject grimm)
        {
            GameObject bat = null;
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public;

            foreach (PlayMakerFSM fsm in grimm.GetComponentsInChildren<PlayMakerFSM>(true))
            {
                try
                {
                    foreach (FsmState state in fsm.FsmStates)
                    {
                        try
                        {
                            foreach (FsmStateAction action in state.Actions)
                            {
                                foreach (FieldInfo field in action.GetType().GetFields(flags))
                                {
                                    object value = field.GetValue(action);

                                    if (field.Name == "spriteFacesRight" && value is bool)
                                        SpriteFacesRight = (bool)value;

                                    FsmGameObject fsmObject = value as FsmGameObject;
                                    if (bat == null && fsmObject != null && fsmObject.Value != null
                                        && fsmObject.Value.name.ToLowerInvariant().Contains("firebat"))
                                    {
                                        bat = fsmObject.Value;
                                    }
                                }
                            }
                        }
                        catch (System.Exception e)
                        {
                            LogDebug("Skipped FSM state " + state.Name + ": " + e.Message);
                        }
                    }
                }
                catch (System.Exception e)
                {
                    LogDebug("Skipped FSM: " + e.Message);
                }
            }

            return bat;
        }

        // Keeps only rendering/animation: removes AI, DamageHero, HealthManager and physics.
        private static void Strip(GameObject go)
        {
            foreach (MonoBehaviour behaviour in go.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (behaviour == null || behaviour is tk2dBaseSprite || behaviour is tk2dSpriteAnimator)
                    continue;
                UnityEngine.Object.DestroyImmediate(behaviour);
            }

            foreach (Collider2D collider in go.GetComponentsInChildren<Collider2D>(true))
                UnityEngine.Object.DestroyImmediate(collider);

            foreach (Rigidbody2D body in go.GetComponentsInChildren<Rigidbody2D>(true))
                UnityEngine.Object.DestroyImmediate(body);

            go.layer = 0;
        }
    }

    // ====================================================================== Session manager

    public class GrimmManager : MonoBehaviour
    {
        internal static bool Protecting;

        private bool active;
        private bool finished;
        private float readyTime;

        private GrimmController grimm;
        private HeroController hero;
        private MeshRenderer heroRenderer;
        private Rigidbody2D heroBody;
        private bool heroWasKinematic;
        private bool previousInvincible;
        private Vector3 heroOffset;
        private readonly List<PlayMakerFSM> disabledFsms = new List<PlayMakerFSM>();

        private void Awake()
        {
            SceneManager.activeSceneChanged += OnSceneChanged;
        }

        private void OnDestroy()
        {
            SceneManager.activeSceneChanged -= OnSceneChanged;
        }

        private void OnSceneChanged(Scene from, Scene to)
        {
            Shutdown();
            finished = false;
            readyTime = 0f;
        }

        private void Update()
        {
            if (active)
            {
                if (hero == null || grimm == null)
                {
                    Shutdown();
                    return;
                }
                EnforceHeroState();
                return;
            }

            if (finished || BossSceneController.Instance == null) return;

            HeroController hc = HeroController.instance;
            if (hc == null || PlayerData.instance == null) return;

            // Wait for the entry animation to finish before taking over.
            bool ready = hc.acceptingInput && !hc.controlReqlinquished
                         && hc.transitionState == HeroTransitionState.WAITING_TO_TRANSITION;
            readyTime = ready ? readyTime + Time.deltaTime : 0f;

            if (readyTime >= 0.15f) Begin(hc);
        }

        private void LateUpdate()
        {
            if (!active || hero == null || grimm == null) return;

            // The Knight follows invisibly so the camera and boss AI track Grimm.
            Vector3 target = grimm.transform.position + heroOffset;
            target.z = hero.transform.position.z;
            hero.transform.position = target;

            if (heroRenderer != null) heroRenderer.enabled = false;
        }

        private void Begin(HeroController hc)
        {
            hero = hc;
            heroRenderer = hc.GetComponent<MeshRenderer>();
            heroBody = hc.GetComponent<Rigidbody2D>();

            Collider2D heroCollider = hc.GetComponent<Collider2D>();
            float feet = heroCollider != null ? heroCollider.bounds.min.y : hc.transform.position.y - 1.3f;

            Vector3 spawn = hc.transform.position;
            spawn.y = feet + PlayableGrimm.BodySize.y * 0.5f - PlayableGrimm.BodyOffset.y + 0.05f;
            spawn.z = hc.transform.position.z - 0.001f;
            heroOffset = hc.transform.position - spawn;

            GameObject clone = UnityEngine.Object.Instantiate(PlayableGrimm.GrimmTemplate);
            clone.transform.position = spawn;
            clone.transform.rotation = Quaternion.identity;
            clone.SetActive(true);
            grimm = clone.AddComponent<GrimmController>();
            grimm.Setup(hc.cState.facingRight ? 1 : -1);

            previousInvincible = PlayerData.instance.isInvincible;
            Protecting = true;

            hc.RelinquishControl();
            hc.StopAnimationControl();

            if (heroBody != null)
            {
                heroWasKinematic = heroBody.isKinematic;
                heroBody.velocity = Vector2.zero;
                heroBody.isKinematic = true;
            }

            // These Knight FSMs read input on their own.
            disabledFsms.Clear();
            foreach (PlayMakerFSM fsm in hc.GetComponents<PlayMakerFSM>())
            {
                string n = fsm.FsmName;
                if (fsm.enabled && (n == "Spell Control" || n == "Nail Arts" || n == "Superdash" || n == "Dream Nail"))
                {
                    fsm.enabled = false;
                    disabledFsms.Add(fsm);
                }
            }

            // Give the Knight back before the victory / exit sequence.
            BossSceneController.Instance.OnBossesDead += delegate
            {
                if (this != null && active)
                {
                    finished = true;
                    RestoreKnight();
                }
            };

            active = true;
        }

        private void EnforceHeroState()
        {
            PlayerData.instance.isInvincible = true;
            hero.acceptingInput = false;
            if (heroBody != null) heroBody.velocity = Vector2.zero;
        }

        // Restores visuals and control. Protection stays until the scene changes.
        private void RestoreKnight()
        {
            if (!active) return;
            active = false;

            if (grimm != null)
            {
                grimm.Cleanup();
                UnityEngine.Object.Destroy(grimm.gameObject);
                grimm = null;
            }

            if (hero != null)
            {
                if (heroRenderer != null) heroRenderer.enabled = true;
                if (heroBody != null)
                {
                    heroBody.isKinematic = heroWasKinematic;
                    heroBody.velocity = Vector2.zero;
                }

                foreach (PlayMakerFSM fsm in disabledFsms)
                    if (fsm != null) fsm.enabled = true;

                hero.RegainControl();
                hero.StartAnimationControl();
            }

            disabledFsms.Clear();
        }

        public void Shutdown()
        {
            RestoreKnight();

            if (Protecting)
            {
                if (PlayerData.instance != null)
                    PlayerData.instance.isInvincible = previousInvincible;
                Protecting = false;
            }
        }
    }

    // ====================================================================== Input

    // Reads HeroActions through reflection, so no InControl assembly reference is needed.
    internal class GrimmInput
    {
        public Vector2 Move;
        public bool JumpHeld, JumpPressed, AttackPressed, CastPressed, DashPressed;

        private bool lastJump, lastAttack, lastCast, lastDash;

        public void Poll()
        {
            object handler = InputHandler.Instance;
            object actions = handler == null ? null : Member(handler, "inputActions");

            bool jump = Held(actions, "jump");
            bool attack = Held(actions, "attack");
            bool cast = Held(actions, "cast") || Held(actions, "quickCast");
            bool dash = Held(actions, "dash");

            JumpPressed = jump && !lastJump;
            AttackPressed = attack && !lastAttack;
            CastPressed = cast && !lastCast;
            DashPressed = dash && !lastDash;
            JumpHeld = jump;

            lastJump = jump;
            lastAttack = attack;
            lastCast = cast;
            lastDash = dash;

            Move = Vector2.zero;
            object moveVector = Member(actions, "moveVector");
            object value = Member(moveVector, "Value");
            if (value is Vector2) Move = (Vector2)value;

            // Fallback for touch layouts that only drive the digital directions.
            if (Held(actions, "left")) Move.x = -1f;
            if (Held(actions, "right")) Move.x = 1f;
            if (Held(actions, "up")) Move.y = 1f;
            if (Held(actions, "down")) Move.y = -1f;
        }

        private static bool Held(object actions, string name)
        {
            object pressed = Member(Member(actions, name), "IsPressed");
            return pressed is bool && (bool)pressed;
        }

        private static object Member(object target, string name)
        {
            if (target == null) return null;

            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public
                                       | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

            for (System.Type t = target.GetType(); t != null; t = t.BaseType)
            {
                FieldInfo field = t.GetField(name, flags);
                if (field != null) return field.GetValue(target);

                PropertyInfo property = t.GetProperty(name, flags);
                if (property != null) return property.GetValue(target, null);
            }

            return null;
        }
    }

    // ====================================================================== Player Grimm

    public class GrimmController : MonoBehaviour
    {
        private const float RunSpeed = 8f;
        private const float JumpSpeed = 19f;
        private const float Gravity = 50f;
        private const float MaxFall = 22f;
        private const float TeleportDistance = 7f;
        private const float Skin = 0.05f;

        private readonly GrimmInput input = new GrimmInput();
        private readonly List<GameObject> bats = new List<GameObject>();

        private tk2dSpriteAnimator animator;
        private MeshRenderer meshRenderer;
        private Vector2 velocity;
        private Vector3 spawnPoint;
        private float baseScaleX;
        private int facing = 1;
        private int terrainMask;
        private bool busy, floating, grounded;
        private float teleportCooldown, castCooldown;

        public void Setup(int direction)
        {
            animator = GetComponent<tk2dSpriteAnimator>();
            meshRenderer = GetComponent<MeshRenderer>();
            if (meshRenderer != null) meshRenderer.enabled = true;

            tk2dBaseSprite sprite = GetComponent<tk2dBaseSprite>();
            if (sprite != null) sprite.color = Color.white;

            terrainMask = LayerMask.GetMask("Terrain");
            baseScaleX = Mathf.Abs(transform.localScale.x);
            spawnPoint = transform.position;
            Face(direction);
            Play("Idle");

            if (animator != null && animator.Library != null)
            {
                List<string> names = new List<string>();
                foreach (tk2dSpriteAnimationClip clip in animator.Library.clips) names.Add(clip.name);
                PlayableGrimm.Instance.Log("Grimm clips: " + string.Join(", ", names.ToArray()));
            }
        }

        private void Update()
        {
            input.Poll();
            if (Time.timeScale <= 0.01f) return;

            float dt = Time.deltaTime;
            teleportCooldown -= dt;
            castCooldown -= dt;

            if (!busy) HandleInput();

            if (!floating)
                velocity.y = Mathf.Max(velocity.y - Gravity * dt, -MaxFall);

            Move(velocity * dt);

            // Safety net if Grimm ever leaves the arena.
            if (transform.position.y < spawnPoint.y - 30f)
            {
                transform.position = spawnPoint;
                velocity = Vector2.zero;
            }
        }

        private void HandleInput()
        {
            float x = Mathf.Abs(input.Move.x) > 0.3f ? Mathf.Sign(input.Move.x) : 0f;
            bool down = input.Move.y < -0.5f;

            if (x != 0f) Face((int)x);
            velocity.x = x * RunSpeed;

            if (input.AttackPressed && down && (input.JumpHeld || !grounded))
            {
                StartCoroutine(DiveDash());
                return;
            }
            if (input.AttackPressed)
            {
                StartCoroutine(Uppercut());
                return;
            }
            if (input.CastPressed && castCooldown <= 0f)
            {
                StartCoroutine(FireBats());
                return;
            }
            if (input.DashPressed && teleportCooldown <= 0f)
            {
                StartCoroutine(Teleport());
                return;
            }

            if (input.JumpPressed && grounded)
            {
                velocity.y = JumpSpeed;
                grounded = false;
            }
            if (!input.JumpHeld && velocity.y > 6f) velocity.y = 6f;

            Play("Idle");
        }

        // ------------------------------------------------------------------ Attacks

        private IEnumerator Uppercut()
        {
            busy = true;
            floating = true;
            velocity = Vector2.zero;
            Play("Uppercut Antic", "Slash Antic");
            yield return new WaitForSeconds(0.2f);

            Play("Uppercut Up", "Uppercut");
            HashSet<HealthManager> hit = new HashSet<HealthManager>();
            velocity = new Vector2(facing * 5f, 24f);

            for (float t = 0f; t < 0.35f; t += Time.deltaTime)
            {
                Damage(BodyCenter + new Vector2(facing * 0.8f, 0.8f), new Vector2(3f, 4f),
                       NailDamage * 2, AttackTypes.Nail, 90f, hit);
                yield return null;
            }

            velocity = Vector2.zero;
            Play("Uppercut End", "Uppercut Recover");
            yield return new WaitForSeconds(0.15f);

            floating = false;
            busy = false;
        }

        private IEnumerator FireBats()
        {
            busy = true;
            floating = true;
            velocity = Vector2.zero;
            castCooldown = 0.9f;
            Play("Cast Antic", "Cast");
            yield return new WaitForSeconds(0.2f);

            Play("Cast");
            float[] heights = { 0.8f, -0.5f, 0.2f };
            foreach (float height in heights)
            {
                SpawnBat(height);
                yield return new WaitForSeconds(0.14f);
            }

            yield return new WaitForSeconds(0.1f);
            floating = false;
            busy = false;
        }

        private IEnumerator Teleport()
        {
            busy = true;
            floating = true;
            velocity = Vector2.zero;
            teleportCooldown = 0.5f;

            Vector2 direction = input.Move.magnitude > 0.3f ? input.Move.normalized : new Vector2(facing, 0f);

            Play("Tele Out", "Teleport Out");
            yield return new WaitForSeconds(0.12f);
            if (meshRenderer != null) meshRenderer.enabled = false;

            // Separate axes let a diagonal teleport slide along floors and walls.
            Move(new Vector2(direction.x * TeleportDistance, 0f));
            Move(new Vector2(0f, direction.y * TeleportDistance));
            yield return new WaitForSeconds(0.08f);

            if (Mathf.Abs(direction.x) > 0.3f) Face(direction.x > 0f ? 1 : -1);
            if (meshRenderer != null) meshRenderer.enabled = true;
            Play("Tele In", "Teleport In");
            yield return new WaitForSeconds(0.12f);

            floating = false;
            busy = false;
        }

        private IEnumerator DiveDash()
        {
            busy = true;
            floating = true;
            velocity = Vector2.zero;
            if (Mathf.Abs(input.Move.x) > 0.3f) Face(input.Move.x > 0f ? 1 : -1);

            // Started from the ground: hop first so there is room to dive.
            if (grounded) Move(new Vector2(0f, 4f));

            Play("Air Dash Antic", "AD Antic");
            yield return new WaitForSeconds(0.2f);

            Play("Air Dash");
            Vector2 diveVelocity = new Vector2(facing * 22f, -22f);
            float angle = Mathf.Atan2(diveVelocity.y, diveVelocity.x) * Mathf.Rad2Deg;
            transform.rotation = Quaternion.Euler(0f, 0f, facing > 0 ? angle : angle + 180f);

            HashSet<HealthManager> hit = new HashSet<HealthManager>();
            velocity = diveVelocity;
            grounded = false;

            for (float t = 0f; t < 0.7f && !grounded; t += Time.deltaTime)
            {
                Damage(BodyCenter, new Vector2(3f, 3f), NailDamage * 3 / 2, AttackTypes.Nail,
                       facing > 0 ? 0f : 180f, hit);
                yield return null;
            }

            transform.rotation = Quaternion.identity;
            velocity = Vector2.zero;
            Play("Idle");
            yield return new WaitForSeconds(0.12f);

            floating = false;
            busy = false;
        }

        private void SpawnBat(float height)
        {
            Vector3 position = transform.position + new Vector3(facing * 1.2f, height, 0f);
            GameObject bat;

            if (PlayableGrimm.BatTemplate != null)
            {
                bat = UnityEngine.Object.Instantiate(PlayableGrimm.BatTemplate);
                bat.transform.position = position;
                Vector3 scale = bat.transform.localScale;
                scale.x = Mathf.Abs(scale.x) * ((facing > 0) == PlayableGrimm.SpriteFacesRight ? 1f : -1f);
                bat.transform.localScale = scale;

                MeshRenderer batRenderer = bat.GetComponent<MeshRenderer>();
                if (batRenderer != null) batRenderer.enabled = true;
            }
            else
            {
                bat = new GameObject("Fallback Firebat");
                bat.transform.position = position;
                SpriteRenderer sr = bat.AddComponent<SpriteRenderer>();
                Texture2D texture = Texture2D.whiteTexture;
                sr.sprite = Sprite.Create(texture, new Rect(0, 0, texture.width, texture.height),
                                          new Vector2(0.5f, 0.5f), texture.width * 2f);
                sr.color = new Color(1f, 0.2f, 0.1f);
            }

            bat.SetActive(true);
            bat.AddComponent<GrimmBat>().Setup(this, facing, NailDamage);
            bats.Add(bat);
        }

        // ------------------------------------------------------------------ Damage

        private static int NailDamage
        {
            get { return Mathf.Max(5, PlayerData.instance.nailDamage); }
        }

        internal void Damage(Vector2 center, Vector2 size, int amount, AttackTypes type,
                             float direction, HashSet<HealthManager> alreadyHit)
        {
            foreach (Collider2D collider in Physics2D.OverlapBoxAll(center, size, 0f))
            {
                HealthManager health = collider.GetComponentInParent<HealthManager>();
                if (health == null || health.hp <= 0 || !alreadyHit.Add(health)) continue;

                health.Hit(new HitInstance
                {
                    Source = gameObject,
                    AttackType = type,
                    DamageDealt = amount,
                    Direction = direction,
                    Multiplier = 1f,
                    MagnitudeMultiplier = 1f,
                    IgnoreInvulnerable = false
                });
            }
        }

        // ------------------------------------------------------------------ Movement

        private Vector2 BodyCenter
        {
            get { return (Vector2)transform.position + PlayableGrimm.BodyOffset; }
        }

        private void Move(Vector2 delta)
        {
            MoveAxis(new Vector2(delta.x, 0f));
            if (delta.y != 0f) grounded = false;
            MoveAxis(new Vector2(0f, delta.y));
        }

        private void MoveAxis(Vector2 delta)
        {
            float distance = delta.magnitude;
            if (distance <= 0f) return;

            Vector2 direction = delta / distance;
            Vector2 size = PlayableGrimm.BodySize - new Vector2(Skin * 2f, Skin * 2f);
            RaycastHit2D hit = Physics2D.BoxCast(BodyCenter, size, 0f, direction, distance + Skin, terrainMask);

            if (hit.collider != null)
            {
                distance = Mathf.Max(0f, hit.distance - Skin);
                if (direction.y < 0f) grounded = true;
                if (direction.y != 0f) velocity.y = 0f;
            }

            transform.position += (Vector3)(direction * distance);
        }

        // ------------------------------------------------------------------ Visuals

        private void Face(int direction)
        {
            facing = direction >= 0 ? 1 : -1;
            Vector3 scale = transform.localScale;
            scale.x = baseScaleX * ((facing > 0) == PlayableGrimm.SpriteFacesRight ? 1f : -1f);
            transform.localScale = scale;
        }

        // Tries exact clip names first, then partial matches.
        private void Play(params string[] candidates)
        {
            if (animator == null || animator.Library == null) return;

            for (int pass = 0; pass < 2; pass++)
            {
                foreach (string candidate in candidates)
                {
                    string wanted = candidate.ToLowerInvariant();
                    foreach (tk2dSpriteAnimationClip clip in animator.Library.clips)
                    {
                        if (string.IsNullOrEmpty(clip.name)) continue;
                        string actual = clip.name.ToLowerInvariant();
                        if (pass == 0 ? actual != wanted : !actual.Contains(wanted)) continue;

                        if (candidate != "Idle" || animator.CurrentClip != clip)
                            animator.PlayFromFrame(clip, 0);
                        return;
                    }
                }
            }
        }

        public void Cleanup()
        {
            StopAllCoroutines();
            foreach (GameObject bat in bats)
                if (bat != null) UnityEngine.Object.Destroy(bat);
            bats.Clear();
        }
    }

    // ====================================================================== Fire bat

    public class GrimmBat : MonoBehaviour
    {
        private readonly HashSet<HealthManager> hit = new HashSet<HealthManager>();
        private GrimmController owner;
        private int direction;
        private int damage;
        private float age;
        private float startY;

        public void Setup(GrimmController controller, int facing, int amount)
        {
            owner = controller;
            direction = facing;
            damage = amount;
            startY = transform.position.y;
        }

        private void Update()
        {
            if (owner == null)
            {
                Destroy(gameObject);
                return;
            }

            age += Time.deltaTime;
            Vector3 position = transform.position;
            position.x += direction * 14f * Time.deltaTime;
            position.y = startY + Mathf.Sin(age * 8f) * 0.4f;
            transform.position = position;

            owner.Damage(position, new Vector2(1.2f, 1f), damage, AttackTypes.Spell,
                         direction > 0 ? 0f : 180f, hit);

            if (age > 2f) Destroy(gameObject);
        }
    }
}