using System;
using BabyClash.Core;
using UnityEngine;

namespace BabyClash
{
    /// <summary>Where a puppet baby's own controls go (online guests send them to the host).</summary>
    public interface IBabyCommandSink
    {
        void Move(BabyController baby, Vector2 input);
        void Action(BabyController baby);
        void Dash(BabyController baby);
    }

    /// <summary>Things that happen to a baby, replayed on online guests' screens.</summary>
    public enum BabyNetEvent : byte
    {
        Hit,
        Threw,
        PickedUp,
        Dashed,
        Shoved,
        Cried,
        Celebrated,
        Giggled,
        Dodged,
        ShieldBroken,
        RoundReset,
    }

    /// <summary>
    /// Gameplay hub for one baby. Turns intents (move / action / dash) into movement, pickups, throws and shoves,
    /// and receives hits. Human input, the CPU brain, animation, HUD and feedback all talk to the baby through this
    /// class and its events, so any of them can be swapped without touching gameplay.
    /// </summary>
    [RequireComponent(typeof(BabyMovement), typeof(BabyDiaperSlot), typeof(BabyHands))]
    public sealed class BabyController : MonoBehaviour
    {
        const int ReachBufferSize = 16;
        const int AimBufferSize = 32;
        const float MinDirectionSqr = 0.0001f;
        const float ShoveRecoilSpeed = 2f;
        const float CryDropSpeed = 2.5f;

        [SerializeField] BabyConfig config;

        [Tooltip("0-based player slot. Also used as the baby's id in item ownership.")]
        [SerializeField] int playerIndex;

        [SerializeField] string displayName = "BABY 1";
        [SerializeField] Color playerColor = new Color(0.25f, 0.55f, 1f);

        [Header("Throw release point (prefab geometry)")]
        [Tooltip("Height above the feet where thrown diapers are released (m).")]
        [SerializeField] float throwReleaseHeight = 0.8f;

        [Tooltip("Distance in front of the baby where thrown items are released (m).")]
        [SerializeField] float throwReleaseDistance = 0.65f;

        [Tooltip("If a wall is in the way, the release point is pulled back this far from it (m).")]
        [SerializeField] float throwReleaseWallGap = 0.25f;

        readonly Collider[] reachBuffer = new Collider[ReachBufferSize];
        readonly Collider[] aimBuffer = new Collider[AimBufferSize];
        BabyMovement movement;
        BabyDiaperSlot diapers;
        BabyHands hands;
        Collider bodyCollider;
        bool activeInRound;
        bool shoveUsed;
        float giggleTimer;
        float invulnerableTimer;
        const float GiggleDuration = 1.8f;
        const float ReviveGrace = 1.5f;

        public int PlayerIndex => playerIndex;
        public string DisplayName => displayName;
        public Color PlayerColor => playerColor;
        public BabyConfig Config => config;
        public CryMeter Cry { get; private set; }
        public BabyStatus Status { get; } = new BabyStatus();
        public BabyMovement Movement => movement;
        public BabyDiaperSlot Diapers => diapers;
        public BabyHands Hands => hands;
        public Collider BodyCollider => bodyCollider;

        /// <summary>False during countdown and after the round ends: no acting and no taking hits.</summary>
        public bool IsActiveInRound => activeInRound;

        public bool IsProtected => diapers.IsProtected;
        public bool IsCrying => Status.IsCrying;

        /// <summary>In the dodge window of a dash: thrown items pass straight through.</summary>
        public bool IsDodging => Status.IsDodging(config.dashDodgeWindow);

        public BabyState State => Status.ToBabyState(IsProtected);

        /// <summary>Scales top speed (the CPU walks slower on easy). 1 = normal.</summary>
        public float SpeedScale { get; set; } = 1f;

        /// <summary>Speed multiplier from power-ups and sticky floors, on top of <see cref="SpeedScale"/>.</summary>
        public float BoostScale { get; set; } = 1f;

        /// <summary>Side in team matches; babies on the same side can't hurt each other.</summary>
        public int Team { get; set; } = -1;

        /// <summary>Scales Cry taken (the boss baby is tougher). 1 = normal.</summary>
        public float CryTakenScale { get; set; } = 1f;

        /// <summary>Scales throw speed and impact (power-ups, the boss). 1 = normal.</summary>
        public float ThrowPower { get; set; } = 1f;

        /// <summary>Top speed while crawling, relative to walking.</summary>
        public const float CrawlSpeed = 0.4f;

        /// <summary>Toddler mode: the baby crawls on all fours at <see cref="CrawlSpeed"/>.</summary>
        public bool Crawling { get; set; }

        /// <summary>Scales how far the baby reaches to pick things up (toddlers reach further). 1 = normal.</summary>
        public float ReachScale { get; set; } = 1f;

        /// <summary>Toddler mode: aim assist covers every direction.</summary>
        public bool FullAimAssist { get; set; }

        /// <summary>Toddler mode: a full meter makes the baby giggle instead of cry.</summary>
        public bool GigglesInsteadOfCrying { get; set; }

        public bool IsGiggling => giggleTimer > 0f;

        /// <summary>Pacifier hits left to absorb.</summary>
        public int ShieldHits { get; set; }

        /// <summary>Who hurt this baby last (gets the credit when it cries).</summary>
        public BabyController LastAttacker { get; private set; }

        /// <summary>
        /// Online guests: the host plays this baby. It only shows what the host sends, and its own controls (if it's
        /// the guest's baby) go to <see cref="CommandSink"/>.
        /// </summary>
        public bool IsPuppet { get; private set; }

        public IBabyCommandSink CommandSink { get; set; }

        public void SetPuppet(bool puppet)
        {
            IsPuppet = puppet;
            movement.SetPuppet(puppet);
            if (!puppet)
                CommandSink = null;
        }

        /// <summary>Online guests: replays something that happened to this baby on the host.</summary>
        public void ShowRemote(BabyNetEvent kind, BabyController other = null, Throwable item = null, BabyHitReport report = default)
        {
            switch (kind)
            {
                case BabyNetEvent.Hit:
                    if (other != null && other != this)
                        LastAttacker = other;
                    HitReceived?.Invoke(this, report);
                    break;
                case BabyNetEvent.Threw:
                    ThrewItem?.Invoke(this, item);
                    break;
                case BabyNetEvent.PickedUp:
                    PickedUpItem?.Invoke(this, item);
                    break;
                case BabyNetEvent.Dashed:
                    Dashed?.Invoke(this);
                    break;
                case BabyNetEvent.Shoved:
                    if (other != null)
                        Shoved?.Invoke(this, other);
                    break;
                case BabyNetEvent.Cried:
                    if (other != null && other != this)
                        LastAttacker = other;
                    StartedCrying?.Invoke(this);
                    break;
                case BabyNetEvent.Celebrated:
                    Celebrated?.Invoke(this);
                    break;
                case BabyNetEvent.Giggled:
                    giggleTimer = GiggleDuration;
                    Giggled?.Invoke(this, other);
                    break;
                case BabyNetEvent.Dodged:
                    Dodged?.Invoke(this);
                    break;
                case BabyNetEvent.ShieldBroken:
                    ShieldBroken?.Invoke(this);
                    break;
                case BabyNetEvent.RoundReset:
                    giggleTimer = invulnerableTimer = 0f;
                    LastAttacker = null;
                    RoundReset?.Invoke(this);
                    break;
            }
        }

        public bool IsAlly(BabyController other) => other != null && other != this && Team >= 0 && other.Team == Team;

        /// <summary>Raised on every action press, even when the baby can't act (menus use it to advance).</summary>
        public event Action<BabyController> ActionPressed;
        public event Action<BabyController, BabyHitReport> HitReceived;
        public event Action<BabyController, Throwable> ThrewItem;
        public event Action<BabyController, Throwable> PickedUpItem;
        public event Action<BabyController> Dashed;

        /// <summary>This baby dashed into another one (shover, victim).</summary>
        public event Action<BabyController, BabyController> Shoved;
        public event Action<BabyController> StartedCrying;
        public event Action<BabyController> RoundReset;
        public event Action<BabyController> Celebrated;

        /// <summary>Toddler mode: the meter filled up and the baby is laughing (baby, who made it laugh).</summary>
        public event Action<BabyController, BabyController> Giggled;
        public event Action<BabyController> Dodged;
        public event Action<BabyController> ShieldBroken;

        /// <summary>Scene/prefab wiring (editor tooling and tests). Call before the object is activated.</summary>
        public void Configure(BabyConfig babyConfig, int index, string babyName, Color color)
        {
            config = babyConfig;
            playerIndex = index;
            displayName = babyName;
            playerColor = color;
        }

        void Awake()
        {
            movement = GetComponent<BabyMovement>();
            diapers = GetComponent<BabyDiaperSlot>();
            hands = GetComponent<BabyHands>();
            bodyCollider = GetComponent<Collider>();

            if (config == null)
            {
                Debug.LogError($"{name}: no BabyConfig assigned, using defaults.", this);
                config = ScriptableObject.CreateInstance<BabyConfig>();
            }

            Cry = new CryMeter(config.maxCry);
            Cry.Filled += HandleCryFilled;
            movement.Initialize(config);
            diapers.Initialize(this, config);
            hands.Initialize(this);
        }

        void OnDestroy()
        {
            if (Cry != null)
                Cry.Filled -= HandleCryFilled;
        }

        void Update()
        {
            if (IsPuppet)
            {
                giggleTimer = Mathf.Max(0f, giggleTimer - Time.deltaTime);
                return;
            }
            Status.Tick(Time.deltaTime);
            giggleTimer = Mathf.Max(0f, giggleTimer - Time.deltaTime);
            invulnerableTimer = Mathf.Max(0f, invulnerableTimer - Time.deltaTime);

            MovementMode mode;
            if (Status.IsDashing)
                mode = MovementMode.Dashing;
            else if (activeInRound && Status.CanMove)
                mode = MovementMode.Free;
            else
                mode = MovementMode.Sliding;
            float speed = SpeedScale * BoostScale * (Crawling ? CrawlSpeed : 1f) *
                (Status.Activity == BabyActivity.Throwing ? config.throwingMoveMultiplier : 1f);
            movement.SetMode(mode, speed);
        }

        public void SetMoveInput(Vector2 input)
        {
            if (IsPuppet)
                CommandSink?.Move(this, input);
            else
                movement.SetMoveInput(input);
        }

        /// <summary>
        /// The one contextual button. In order: grab a diaper if you have none and one is in reach; throw the toy
        /// you're holding; grab a toy in reach; throw your diaper.
        /// </summary>
        public void PressAction()
        {
            // Sampled first: a press that advances a menu must not also throw in the fresh round.
            bool couldAct = activeInRound;
            ActionPressed?.Invoke(this);
            if (IsPuppet)
            {
                CommandSink?.Action(this);
                return;
            }
            if (!couldAct)
                return;

            if (diapers.HasRoom && TryPickUp(true))
                return;
            if (hands.IsHolding)
            {
                TryThrow();
                return;
            }
            if (!TryPickUp(false))
                TryThrow();
        }

        /// <summary>Picks up the closest diaper (if there's room) or else toy within reach.</summary>
        public bool TryPickUp(bool diapersOnly = false)
        {
            if (IsPuppet || !activeInRound || !Status.CanAct)
                return false;

            bool wantDiaper = diapers.HasRoom;
            bool wantToy = !diapersOnly && !hands.IsHolding;
            if (!wantDiaper && !wantToy)
                return false;

            Vector3 center = diapers.Socket.position;
            int count = Physics.OverlapSphereNonAlloc(center, config.pickupRadius * ReachScale, reachBuffer,
                Physics.AllLayers, QueryTriggerInteraction.Collide);

            Diaper nearestDiaper = null;
            Toy nearestToy = null;
            float diaperDistance = float.MaxValue;
            float toyDistance = float.MaxValue;
            for (int i = 0; i < count; i++)
            {
                Rigidbody body = reachBuffer[i].attachedRigidbody;
                reachBuffer[i] = null;
                if (body == null)
                    continue;

                float distance = (body.position - center).sqrMagnitude;
                if (wantDiaper && body.TryGetComponent(out Diaper diaper) && diaper.CanBePickedUp && distance < diaperDistance)
                {
                    nearestDiaper = diaper;
                    diaperDistance = distance;
                }
                else if (wantToy && body.TryGetComponent(out Toy toy) && toy.CanBePickedUp && distance < toyDistance)
                {
                    nearestToy = toy;
                    toyDistance = distance;
                }
            }

            Throwable picked = null;
            if (nearestDiaper != null && diapers.TryEquip(nearestDiaper))
                picked = nearestDiaper;
            else if (nearestToy != null && hands.TryPickUp(nearestToy))
                picked = nearestToy;
            if (picked == null)
                return false;

            Status.StartCooldown(config.actionCooldown);
            PickedUpItem?.Invoke(this, picked);
            return true;
        }

        /// <summary>Throws the held toy, or else the outermost worn diaper, where the baby faces (with aim assist).</summary>
        public bool TryThrow() => Throw(null);

        /// <summary>Throws in an exact direction, without aim assist (the CPU aims for itself).</summary>
        public bool TryThrowToward(Vector3 direction) => Throw(Flatten(direction, movement.Facing));

        bool Throw(Vector3? aim)
        {
            if (IsPuppet || !activeInRound || (!hands.IsHolding && diapers.Count == 0))
                return false;
            if (!Status.TryBeginThrow(config.throwDuration, config.actionCooldown))
                return false;

            Vector3 direction = aim ?? ResolveThrowDirection();
            movement.FaceInstantly(direction);

            Throwable item;
            Vector3 origin;
            if (hands.IsHolding)
            {
                // Toys go from the overhead hold point, forward.
                item = hands.TakeForThrow();
                origin = ClearRelease(hands.Socket.position + direction * (throwReleaseDistance * 0.5f), direction);
            }
            else
            {
                item = diapers.TakeForThrow();
                origin = ClearRelease(transform.position + Vector3.up * throwReleaseHeight + direction * throwReleaseDistance, direction);
            }

            item.Launch(this, origin, direction, config.throwStrength * ThrowPower);
            ThrewItem?.Invoke(this, item);
            return true;
        }

        /// <summary>Belly-slide dash in the stick direction (or facing). Bumping into a baby shoves it.</summary>
        public bool PressDash()
        {
            if (IsPuppet)
            {
                CommandSink?.Dash(this);
                return false;
            }
            if (!activeInRound || !Status.TryBeginDash(config.dashDuration, config.dashCooldown))
                return false;

            Vector3 direction = movement.InputDirection;
            if (direction == Vector3.zero)
                direction = movement.Facing;
            movement.BeginDash(direction * config.dashSpeed);
            shoveUsed = false;
            Dashed?.Invoke(this);
            return true;
        }

        /// <summary>Applies a thrown item's hit using this baby's current defense. False if the hit was ignored.</summary>
        public bool ReceiveHit(in HitRequest request, Vector3 direction, Vector3 point, bool isDirectHit,
            BabyController attacker = null)
        {
            if (IsPuppet || IsDodging)
                return false;
            if (attacker != null && attacker != this)
                LastAttacker = attacker;
            return ApplyHit(request, direction, point, isDirectHit, HitSource.Thrown);
        }

        /// <summary>A dashing baby bumped into this one: knockback, a little Cry, and the held toy flies loose.</summary>
        public bool ReceiveShove(BabyController shover, Vector3 direction)
        {
            if (IsPuppet || !activeInRound || Status.IsCrying)
                return false;

            LastAttacker = shover;
            BabyConfig shoverConfig = shover.Config;
            direction = Flatten(direction, -movement.Facing);
            hands.DropHeld((direction + Vector3.up) * shoverConfig.shoveDropSpeed);
            var request = new HitRequest(shoverConfig.shoveCry, shoverConfig.shoveKnockback, 1f);
            Vector3 point = bodyCollider != null ? bodyCollider.ClosestPoint(shover.transform.position) : transform.position;
            return ApplyHit(request, direction, point, false, HitSource.Shove);
        }

        public void SetActiveInRound(bool active)
        {
            activeInRound = active;
            if (!active)
                movement.SetMoveInput(Vector2.zero);
        }

        /// <summary>Back to a fresh baby at the given spawn. Items are forgotten here and re-handed by the round manager.</summary>
        public void ResetForRound(Vector3 position, Quaternion rotation)
        {
            SetActiveInRound(false);
            Status.Reset();
            Cry.Reset();
            diapers.ForgetAll();
            hands.ForgetHeld();
            shoveUsed = false;
            LastAttacker = null;
            giggleTimer = invulnerableTimer = 0f;
            ShieldHits = 0;
            BoostScale = ThrowPower = 1f;
            movement.Teleport(position, rotation);
            RoundReset?.Invoke(this);
        }

        /// <summary>Back into a running round with a calm meter (modes where crying isn't the end). Keeps its diaper.</summary>
        public void Revive(Vector3 position, Quaternion rotation)
        {
            Status.Reset();
            Cry.Reset();
            LastAttacker = null;
            movement.Teleport(position, rotation);
            invulnerableTimer = ReviveGrace;
            SetActiveInRound(true);
            RoundReset?.Invoke(this);
        }

        public void NotifyDodged() => Dodged?.Invoke(this);

        /// <summary>Holds the baby in place for a moment (bubbles).</summary>
        public bool Trap(float seconds)
        {
            if (IsPuppet || !activeInRound || IsDodging || invulnerableTimer > 0f || !Status.ApplyStun(seconds))
                return false;
            movement.ApplyKnockback(Vector3.zero, 0f);
            return true;
        }

        public void Celebrate() => Celebrated?.Invoke(this);

        /// <summary>Cries without a full meter (lost on time). The round is already decided when this is called.</summary>
        public void BurstIntoTears()
        {
            if (!Status.IsCrying && !IsPuppet)
                HandleCryFilled();
        }

        bool ApplyHit(in HitRequest request, Vector3 direction, Vector3 point, bool isDirectHit, HitSource source)
        {
            if (IsPuppet || !activeInRound || Status.IsCrying || invulnerableTimer > 0f || IsGiggling)
                return false;

            if (ShieldHits > 0)
            {
                ShieldHits--;
                movement.ApplyKnockback(Flatten(direction, -movement.Facing) * 2f, 0f);
                ShieldBroken?.Invoke(this);
                return false;
            }

            bool wasProtected = IsProtected;
            HitOutcome outcome = HitResolver.Resolve(request, config.GetDefense(wasProtected), config.knockbackResistance);
            direction = Flatten(direction, -movement.Facing);

            // May fill the meter, which starts crying (see HandleCryFilled) before the knockback lands. Intended:
            // the final hit still sends the loser flying.
            float cryAdded = Cry.Add(outcome.Cry * CryTakenScale);
            movement.ApplyKnockback(direction * outcome.KnockbackSpeed, outcome.KnockbackSpeed * config.knockbackLift);
            if (!Status.IsCrying)
                Status.ApplyStun(outcome.StunDuration);

            HitReceived?.Invoke(this, new BabyHitReport(point, direction, cryAdded, outcome.KnockbackSpeed,
                wasProtected, isDirectHit, source));
            return true;
        }

        void OnCollisionEnter(Collision collision) => TryShove(collision);

        void OnCollisionStay(Collision collision) => TryShove(collision);

        void TryShove(Collision collision)
        {
            if (IsPuppet || !Status.IsDashing || shoveUsed || !activeInRound)
                return;
            Rigidbody otherBody = collision.rigidbody;
            if (otherBody == null || !otherBody.TryGetComponent(out BabyController victim) || victim == this || IsAlly(victim))
                return;

            shoveUsed = true;
            Vector3 direction = Flatten(victim.transform.position - transform.position, movement.Facing);
            Status.EndDash();
            movement.ApplyKnockback(-direction * ShoveRecoilSpeed, 0f);
            if (victim.ReceiveShove(this, direction))
                Shoved?.Invoke(this, victim);
        }

        void HandleCryFilled()
        {
            if (IsPuppet)
                return;
            if (GigglesInsteadOfCrying)
            {
                giggleTimer = GiggleDuration;
                Status.ApplyStun(GiggleDuration * 0.6f);
                BabyController joker = LastAttacker;
                // Not inside the meter's own event: it is still reporting that it's full.
                Cry.Reset();
                Giggled?.Invoke(this, joker);
                return;
            }
            Status.StartCrying();
            movement.SetMoveInput(Vector2.zero);
            hands.DropHeld(Vector3.up * CryDropSpeed);
            StartedCrying?.Invoke(this);
        }

        /// <summary>Facing direction, nudged toward the opponent closest to it within the aim-assist cone.</summary>
        Vector3 ResolveThrowDirection()
        {
            Vector3 facing = movement.Facing;
            if (config.aimAssistAngle <= 0f || config.aimAssistRange <= 0f)
                return facing;

            Vector3 origin = transform.position;
            int count = Physics.OverlapSphereNonAlloc(origin, config.aimAssistRange, aimBuffer,
                Physics.AllLayers, QueryTriggerInteraction.Ignore);

            Vector3 best = facing;
            float bestAngle = FullAimAssist ? 180f : config.aimAssistAngle;
            for (int i = 0; i < count; i++)
            {
                Rigidbody body = aimBuffer[i].attachedRigidbody;
                aimBuffer[i] = null;
                if (body == null || !body.TryGetComponent(out BabyController other) || other == this || other.IsCrying || IsAlly(other))
                    continue;

                Vector3 toOther = other.transform.position - origin;
                toOther.y = 0f;
                if (toOther.sqrMagnitude < MinDirectionSqr)
                    continue;

                float angle = Vector3.Angle(facing, toOther);
                if (angle <= bestAngle)
                {
                    bestAngle = angle;
                    best = toOther.normalized;
                }
            }
            return best;
        }

        /// <summary>Pulls a release point back if it would be inside a wall the baby is hugging.</summary>
        Vector3 ClearRelease(Vector3 release, Vector3 direction)
        {
            Vector3 from = new Vector3(transform.position.x, release.y, transform.position.z);
            float distance = Vector3.Distance(from, release);
            if (distance > 0.001f
                && Physics.Raycast(from, direction, out RaycastHit hit, distance, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore)
                && hit.rigidbody == null)
            {
                release = hit.point - direction * throwReleaseWallGap;
            }
            return release;
        }

        static Vector3 Flatten(Vector3 direction, Vector3 fallback)
        {
            direction.y = 0f;
            return direction.sqrMagnitude < MinDirectionSqr ? fallback : direction.normalized;
        }
    }
}
