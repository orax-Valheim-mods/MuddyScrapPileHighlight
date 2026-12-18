using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using UnityEngine;

namespace MuddyScrapPileHighlight
{
    /// <summary>
    /// Works out which pieces of the tracked mud scraps a pickaxe blow would strike right
    /// now, for the shells to tint.
    ///
    /// The test copies Attack.DoMeleeAttack, not a ray from the crosshair: the two do not
    /// line up. A blow casts a fan of spheres from the attack joint along the body facing -
    /// Attack.GetMeleeAttackDir only takes the pitch from the aim, and a pickaxe allows
    /// none - and, because m_hitThroughWalls is off, keeps only the first collider of each
    /// ray. MineRock5 turns that collider into the hit area it damages, and its damage loop
    /// stops at the first heightmap it meets when nothing else was struck before it.
    ///
    /// The fan is cast whole, in the game's order, so its terrain stop stays the same.
    ///
    /// No thin-line sight test is added: the sphere is the game's own test, and a thin line
    /// rejected pieces the sphere really reaches.
    ///
    /// Only the normal pickaxe swing is modelled: mineable by a pickaxe (m_pickaxeSpecial)
    /// that stops on the first collider (m_hitThroughWalls off). Another character in front
    /// of the hand would stop a ray here, as a hostile one stops the blow; the crypt is
    /// scoped to a lone player.
    ///
    /// WatchWhereYouStab rewrites the real blow from the shared attack data: its aim follows
    /// the camera pitch, with a fixed origin height and an angle correction. When that plugin
    /// is loaded, its live settings are applied here too so the tint follows the real swing.
    /// </summary>
    internal class PickaxeTargets
    {
        /// <summary>
        /// A pass is one sphere cast per four degrees - about thirty - which is too much
        /// for every frame. A twentieth of a second of lag is invisible while aiming.
        /// </summary>
        private const float UpdateInterval = 0.05f;

        /// <summary>Attack.DoMeleeAttack's own step between two spheres of the fan.</summary>
        private const float FanStep = 4f;

        /// <summary>Attack.m_attackMask and m_attackMaskTerrain, resolved on first use.</summary>
        private static int plainMask;
        private static int terrainMask;

        private readonly ModConfig config;
        private readonly ManualLogSource log;

        /// <summary>The pieces a blow would hit, as the last pass found them.</summary>
        private readonly HashSet<MineRock5.HitArea> targets = new HashSet<MineRock5.HitArea>();

        /// <summary>The pieces the pass in progress has found.</summary>
        private readonly HashSet<MineRock5.HitArea> found = new HashSet<MineRock5.HitArea>();

        /// <summary>
        /// Whether the blow has already struck something other than the terrain. MineRock5's
        /// damage loop stops at the first heightmap it meets while nothing else was struck
        /// before it, so the pieces a fan reaches after that are never damaged.
        /// </summary>
        private bool sawNonTerrain;

        /// <summary>
        /// One ray's raw hits. It has to hold Attack.s_hits2's 50: a sphere of
        /// m_attackRayWidth touching a dense mud pile overlaps dozens of colliders, and a
        /// shorter buffer returns an arbitrary subset - the nearest obstacle can be missing,
        /// which names a piece the game never faces first.
        /// </summary>
        private readonly RaycastHit[] hits = new RaycastHit[50];

        private float nextCheck;
        private float nextDiagnostics;
        private int rays;
        private int rawHits;
        private int chunkHits;
        private int loggedRays = -1;
        private int loggedRawHits = -1;
        private int loggedChunkHits = -1;
        private int loggedFound = -1;
        private bool loggedWeapon;
        private bool loggedTargeting;
        private bool loggedWatchWhereYouStab;
        private bool loggedWatchWhereYouStabFallback;

        /// <summary>The WatchWhereYouStab plugin settings, resolved from its loaded assembly.</summary>
        private static FieldInfo watchInstanceField;
        private static FieldInfo watchMaxAngleField;
        private static FieldInfo watchFixedHeightField;
        private static FieldInfo watchAngleCorrectionField;
        private static float nextWatchSearch;
        private string lastSkip;
        private string lastAreaLog;

        internal PickaxeTargets(ModConfig config, ManualLogSource log)
        {
            this.config = config;
            this.log = log;
        }

        /// <summary>Do not keep a reference across ticks: the set is swapped as blows move.</summary>
        internal HashSet<MineRock5.HitArea> Targets => targets;

        /// <summary>Re-runs the test when its turn comes. Cheap to call every frame.</summary>
        internal void Tick(HashSet<GameObject> tracked, float now)
        {
            if (now < nextCheck)
            {
                return;
            }

            nextCheck = now + UpdateInterval;
            Recompute(tracked);
        }

        private void Recompute(HashSet<GameObject> tracked)
        {
            found.Clear();
            sawNonTerrain = false;
            rays = 0;
            rawHits = 0;
            chunkHits = 0;

            Player player = Player.m_localPlayer;
            ItemDrop.ItemData weapon = player != null ? player.GetCurrentWeapon() : null;
            Attack attack = weapon != null ? weapon.m_shared.m_attack : null;

            if (
                config.DebugLog.Value
                && config.PickaxeTarget.Value
                && weapon != null
                && !loggedWeapon
            )
            {
                // One line per session: without the swing's real numbers there is no
                // telling why a piece was or was not found.
                loggedWeapon = true;
                log.LogInfo(
                    $"Pickaxe target: {DescribeWeapon(weapon, attack, player)} - "
                        + $"recognised {IsPickaxe(weapon, attack)}"
                );
            }

            if (!config.PickaxeTarget.Value)
            {
                LogSkip("PickaxeTarget is off");
                Publish();
                return;
            }

            if (!IsPickaxe(weapon, attack))
            {
                LogSkip($"not a pickaxe blow ({weapon?.m_shared.m_skillType})");
                Publish();
                return;
            }

            // The swing frame, built once: the joint, the facing Attack.Start gives the
            // body, the hand it casts from and the direction GetMeleeAttackDir returns.
            Transform joint = ResolveAttackJoint(attack, player);
            Quaternion rotation = SwingRotation(player, player.transform);
            Vector3 forward = rotation * Vector3.forward;
            Vector3 aim = player.GetAimDir(joint.position);
            aim.x = forward.x;
            aim.z = forward.z;
            aim.Normalize();

            // WatchWhereYouStab lets the blow follow the camera pitch and changes the origin.
            float height = attack.m_attackHeight;
            float maxYAngle = attack.m_maxYAngle;
            if (
                ResolveWatchWhereYouStab(
                    out float watchMaxAngle,
                    out bool watchFixedHeight,
                    out float watchCorrection
                )
            )
            {
                maxYAngle = Mathf.Max(maxYAngle, watchMaxAngle);
                if (watchFixedHeight)
                {
                    height = 1f;
                }

                if (watchCorrection != 0f)
                {
                    aim = Vector3.RotateTowards(
                        aim,
                        Mathf.Sign(watchCorrection) * Vector3.up,
                        Mathf.Deg2Rad * Mathf.Abs(watchCorrection),
                        0f
                    );
                }

                if (config.DebugLog.Value && !loggedWatchWhereYouStab)
                {
                    loggedWatchWhereYouStab = true;
                    log.LogInfo(
                        $"Pickaxe target: WatchWhereYouStab aim applied - "
                            + $"max pitch {maxYAngle:0} deg, height {height:0.0} m, "
                            + $"correction {watchCorrection:0} deg"
                    );
                }
            }

            Vector3 attackDir = Vector3.RotateTowards(forward, aim, Mathf.Deg2Rad * maxYAngle, 10f);
            Vector3 origin =
                joint.position
                + Vector3.up * height
                + (rotation * Vector3.right) * attack.m_attackOffset;

            int mask = attack.m_hitTerrain ? ResolveTerrainMask() : ResolvePlainMask();
            float range = attack.m_attackRange;
            float width = attack.m_attackRayWidth;
            float half = attack.m_attackAngle * 0.5f;

            // The fan is built in the body's local space, exactly as DoMeleeAttack does.
            Vector3 localDir = Quaternion.Inverse(rotation) * attackDir;

            for (float step = -half; step <= half; step += FanStep)
            {
                rays++;

                Quaternion turn =
                    attack.m_attackType == Attack.AttackType.Horizontal
                        ? Quaternion.Euler(0f, 0f - step, 0f)
                        : Quaternion.Euler(step, 0f, 0f);
                Vector3 dir = rotation * (turn * localDir);

                int count = Count(origin, dir, width, range, mask);

                rawHits += count;
                if (CollectRay(count, player, attack, origin, dir, attackDir, step, tracked))
                {
                    // The game's damage loop stopped on the terrain: the rays left in the
                    // fan would strike nothing.
                    break;
                }
            }

            LogDiagnostics();
            Publish();
        }

        /// <summary>
        /// Reads WatchWhereYouStab's live settings when its plugin is loaded. Its aim patch
        /// changes the real blow's pitch, origin height and angle correction, so a model
        /// without them tints pieces the swing can never reach.
        /// </summary>
        private bool ResolveWatchWhereYouStab(
            out float maxAngle,
            out bool fixedHeight,
            out float correction
        )
        {
            maxAngle = 0f;
            fixedHeight = false;
            correction = 0f;

            if (watchInstanceField == null)
            {
                if (Time.time < nextWatchSearch)
                {
                    return false;
                }

                nextWatchSearch = Time.time + 2f;
                Type pluginType = Type.GetType(
                    "VerticalAttacks.WatchWhereYouStab, WatchWhereYouStab",
                    false
                );
                if (pluginType == null)
                {
                    foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        pluginType = assembly.GetType("VerticalAttacks.WatchWhereYouStab", false);
                        if (pluginType != null)
                        {
                            break;
                        }
                    }
                }

                if (pluginType == null)
                {
                    return false;
                }

                const BindingFlags Flags =
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                watchInstanceField = pluginType.GetField(
                    "Instance",
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic
                );
                watchMaxAngleField = pluginType.GetField("MaxAngle", Flags);
                watchFixedHeightField = pluginType.GetField("FixedHeight", Flags);
                watchAngleCorrectionField = pluginType.GetField("AngleCorrection", Flags);
                if (
                    watchInstanceField == null
                    || watchMaxAngleField == null
                    || watchFixedHeightField == null
                    || watchAngleCorrectionField == null
                )
                {
                    watchInstanceField = null;
                    WarnWatchWhereYouStabFallback(
                        $"{pluginType.FullName} does not expose Instance, MaxAngle, "
                            + "FixedHeight and AngleCorrection"
                    );
                    return false;
                }
            }

            object instance = watchInstanceField.GetValue(null);
            if (instance == null)
            {
                return false;
            }

            try
            {
                maxAngle = ReadConfigValue<float>(watchMaxAngleField, instance);
                fixedHeight = ReadConfigValue<bool>(watchFixedHeightField, instance);
                correction = ReadConfigValue<float>(watchAngleCorrectionField, instance);
                return true;
            }
            catch (Exception exception)
            {
                WarnWatchWhereYouStabFallback(
                    $"cannot read its settings ({exception.GetType().Name}: "
                        + $"{exception.Message})"
                );
                return false;
            }
        }

        /// <summary>Warns once when the loaded plugin cannot be followed.</summary>
        private void WarnWatchWhereYouStabFallback(string reason)
        {
            if (loggedWatchWhereYouStabFallback)
            {
                return;
            }

            loggedWatchWhereYouStabFallback = true;
            log.LogWarning(
                $"WatchWhereYouStab is loaded but {reason}. Pickaxe target falls back to "
                    + "vanilla attack data and may mark pieces the swing cannot reach."
            );
        }

        /// <summary>Reads the live Value of a BepInEx ConfigEntry held in a private field.</summary>
        private static T ReadConfigValue<T>(FieldInfo field, object instance)
        {
            object entry = field.GetValue(instance);
            if (entry == null)
            {
                throw new InvalidOperationException($"{field.Name} is null");
            }

            PropertyInfo value = entry.GetType().GetProperty("Value");
            if (value == null)
            {
                throw new InvalidOperationException($"{field.Name} has no Value property");
            }

            return (T)value.GetValue(entry);
        }

        /// <summary>
        /// The facing Attack.Start gives the body before the swing, which is the facing the
        /// fan is cast from. The option "Attack towards look direction" off means a blow
        /// goes where the cursor points, whatever way the body currently stands. On, a
        /// moving player turns to the way they walk and a still one keeps its facing.
        /// </summary>
        private static Quaternion SwingRotation(Player player, Transform body)
        {
            if (!player.AttackTowardsPlayerLookDir)
            {
                return player.GetLookYaw();
            }

            Vector3 move = player.GetMoveDir();
            move.y = 0f;

            return move.sqrMagnitude > 0.01f ? Quaternion.LookRotation(move) : body.rotation;
        }

        /// <summary>
        /// The joint a blow starts from, the way Attack.GetAttackOrigin finds it: a named
        /// bone under the visual, or the body itself for the empty name a pickaxe uses.
        /// </summary>
        private static Transform ResolveAttackJoint(Attack attack, Player player)
        {
            string joint = attack.m_attackOriginJoint;
            if (string.IsNullOrEmpty(joint))
            {
                return player.transform;
            }

            Transform visual =
                player.GetVisual() != null ? player.GetVisual().transform : player.transform;
            foreach (Transform candidate in visual.GetComponentsInChildren<Transform>(true))
            {
                if (candidate.name == joint)
                {
                    return candidate;
                }
            }

            return player.transform;
        }

        /// <summary>
        /// Names once the gate that stopped the pass, so a debug run that finds nothing
        /// says why.
        /// </summary>
        private void LogSkip(string reason)
        {
            if (!config.DebugLog.Value || reason == lastSkip)
            {
                return;
            }

            lastSkip = reason;
            log.LogInfo($"Pickaxe target skipped: {reason}");
        }

        /// <summary>What the game will test the next blow with, for the log.</summary>
        private static string DescribeWeapon(ItemDrop.ItemData weapon, Attack attack, Player player)
        {
            string held =
                $"{weapon.m_shared.m_name} ({weapon.m_shared.m_itemType}, "
                + $"{weapon.m_shared.m_skillType})";

            if (attack == null)
            {
                return held + " - no attack data";
            }

            Transform joint = ResolveAttackJoint(attack, player);
            string origin =
                joint == player.transform
                    ? "body"
                    : $"{joint.name} (joint '{attack.m_attackOriginJoint}')";

            return held
                + $" - attack {attack.m_attackType}, "
                + $"range {attack.m_attackRange:0.0} m, width {attack.m_attackRayWidth:0.00}, "
                + $"arc {attack.m_attackAngle:0} deg, max pitch {attack.m_maxYAngle:0} deg, "
                + $"height {attack.m_attackHeight:0.0}, offset {attack.m_attackOffset:0.0}, "
                + $"through walls {attack.m_hitThroughWalls}, special {attack.m_pickaxeSpecial}, "
                + $"origin {origin}";
        }

        /// <summary>
        /// True for the pickaxe swing this model describes: a pickaxe that mines every area
        /// its fan lands on and stops on the first collider. The two flags are part of the
        /// model, not of the weapon check, so a weapon with other data is left alone rather
        /// than predicted wrongly. The secondary attack is not consulted: a blow is the
        /// normal swing.
        /// </summary>
        private static bool IsPickaxe(ItemDrop.ItemData weapon, Attack attack)
        {
            return attack != null
                && weapon.m_shared.m_skillType == Skills.SkillType.Pickaxes
                && attack.m_pickaxeSpecial
                && !attack.m_hitThroughWalls
                && (
                    attack.m_attackType == Attack.AttackType.Horizontal
                    || attack.m_attackType == Attack.AttackType.Vertical
                );
        }

        /// <summary>
        /// One sphere cast down one fan ray, or one plain raycast when the blow sweeps no
        /// width at all.
        /// </summary>
        private int Count(Vector3 origin, Vector3 dir, float width, float range, int mask)
        {
            return width > 0f
                ? Physics.SphereCastNonAlloc(
                    origin,
                    width,
                    dir,
                    hits,
                    Mathf.Max(0f, range - width),
                    mask,
                    QueryTriggerInteraction.Ignore
                )
                : Physics.RaycastNonAlloc(
                    origin,
                    dir,
                    hits,
                    range,
                    mask,
                    QueryTriggerInteraction.Ignore
                );
        }

        /// <summary>
        /// The collider one fan ray acts on: the nearest hit that DoMeleeAttack accepts.
        /// Hits on the player are dropped - the cast starts inside the player's own capsule -
        /// as are hits behind the attack direction, which the game filters out too.
        /// Returns true when the blow's damage loop would stop on the terrain and end the
        /// whole fan.
        /// </summary>
        private bool CollectRay(
            int count,
            Player player,
            Attack attack,
            Vector3 origin,
            Vector3 dir,
            Vector3 attackDir,
            float step,
            HashSet<GameObject> tracked
        )
        {
            RaycastHit hit = FirstAccepted(count, player, attack, origin, dir, attackDir);
            if (hit.collider == null)
            {
                return false;
            }

            if (IsTerrain(hit.collider))
            {
                // MineRock5.Damage walks the hit points in fan order and stops at the first
                // heightmap when nothing else was struck before it.
                return !sawNonTerrain;
            }

            sawNonTerrain = true;

            // A creature takes the blow; what stands behind it is out of reach.
            if (hit.collider.GetComponentInParent<Character>(true) != null)
            {
                return false;
            }

            MineRock5 chunk = hit.collider.GetComponentInParent<MineRock5>(true);
            if (chunk == null)
            {
                // A wall, a prop or the ground: the blow stops here.
                return false;
            }

            chunkHits++;

            if (tracked.Contains(chunk.gameObject) || IsMudChunk(chunk, tracked))
            {
                bool added = AddArea(chunk, hit.collider);
                LogArea(chunk, hit, step, added);
            }

            return false;
        }

        /// <summary>
        /// One line per changed hit, for a debug run: the ray, the piece, its health and
        /// whether it made the target set.
        /// </summary>
        private void LogArea(MineRock5 chunk, RaycastHit hit, float step, bool added)
        {
            if (!config.DebugLog.Value)
            {
                return;
            }

            int index = chunk.GetAreaIndex(hit.collider);
            MineRock5.HitArea area = chunk.GetHitArea(index);
            string line =
                $"Pickaxe area: step {step:0} deg, d {hit.distance:0.00} m, "
                + $"index {index}, "
                + $"health {(area != null ? area.m_health : -1f):0.##}, "
                + $"added {added}, point {hit.point}";

            if (line == lastAreaLog)
            {
                return;
            }

            lastAreaLog = line;
            log.LogInfo(line);
        }

        /// <summary>
        /// The nearest collider the game would keep on one ray. Its fan keeps the first hit
        /// only because m_hitThroughWalls is off for a pickaxe; the player and hits behind
        /// the attack direction are skipped first, exactly as DoMeleeAttack does.
        /// </summary>
        private RaycastHit FirstAccepted(
            int count,
            Player player,
            Attack attack,
            Vector3 origin,
            Vector3 dir,
            Vector3 attackDir
        )
        {
            RaycastHit first = default;
            float nearest = float.MaxValue;

            for (int i = 0; i < count; i++)
            {
                RaycastHit hit = hits[i];
                if (hit.collider == null)
                {
                    continue;
                }

                if (hit.collider.GetComponentInParent<Character>(true) == player)
                {
                    continue;
                }

                Vector3 point = hit.point;
                if (hit.normal == -dir && point == Vector3.zero)
                {
                    // A sphere that starts inside a collider reports no contact point.
                    point =
                        hit.collider is MeshCollider
                            ? origin + dir * attack.m_attackRange
                            : hit.collider.ClosestPoint(origin);
                }

                if (attack.m_attackAngle < 180f && Vector3.Dot(point - origin, attackDir) <= 0f)
                {
                    continue;
                }

                if (hit.distance < nearest)
                {
                    nearest = hit.distance;
                    first = hit;
                }
            }

            return first;
        }

        /// <summary>
        /// True for the terrain, the object Projectile.FindHitObject names for a hit and
        /// MineRock5.Damage checks for a Heightmap: the heightmap carries the collider.
        /// </summary>
        private static bool IsTerrain(Collider collider)
        {
            IDestructible destructible = collider.GetComponentInParent<IDestructible>();
            GameObject owner =
                destructible != null
                    ? (destructible as MonoBehaviour).gameObject
                    : (
                        collider.attachedRigidbody != null
                            ? collider.attachedRigidbody.gameObject
                            : collider.gameObject
                    );

            return owner.GetComponent<Heightmap>() != null;
        }

        /// <summary>
        /// True for a chunk the mod treats as a mud scrap: the tracked one itself, one of
        /// its parents (the tracked object can be a child of the fracturable root) or any
        /// chunk whose own display name says it is a mud pile.
        /// </summary>
        private static bool IsMudChunk(MineRock5 chunk, HashSet<GameObject> tracked)
        {
            if (PileTracker.IsMuddyMineRock(chunk.gameObject))
            {
                return true;
            }

            for (Transform up = chunk.transform; up != null; up = up.parent)
            {
                if (tracked.Contains(up.gameObject))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Turns the collider a ray stopped on into the piece the blow would break:
        /// MineRock5.Damage maps that exact collider back to its hit area, and a pickaxe
        /// strikes every area its fan lands on.
        /// </summary>
        private bool AddArea(MineRock5 chunk, Collider collider)
        {
            int index = chunk.GetAreaIndex(collider);
            MineRock5.HitArea area = chunk.GetHitArea(index);
            if (area == null || area.m_meshRenderer == null)
            {
                return false;
            }

            // A piece already broken keeps its collider for a while, but MineRock5.Damage
            // refuses it - "Already destroyed" - so a blow there changes nothing and
            // tinting it promises a hit that never lands.
            if (area.m_health <= 0f)
            {
                return false;
            }

            found.Add(area);
            return true;
        }

        /// <summary>
        /// Swaps the pass just finished into the live set. DebugLog reports only the moment
        /// a blow gains or loses its pieces, so sweeping over a pile does not fill the log.
        /// </summary>
        private void Publish()
        {
            if (found.SetEquals(targets))
            {
                return;
            }

            targets.Clear();
            targets.UnionWith(found);

            if (config.DebugLog.Value && (targets.Count > 0) != loggedTargeting)
            {
                loggedTargeting = targets.Count > 0;
                log.LogInfo(
                    loggedTargeting
                        ? $"Pickaxe target: {targets.Count} piece(s) in reach of the next blow"
                        : "Pickaxe target: nothing in reach of the next blow"
                );
            }
        }

        /// <summary>One line a second while the numbers change, for a debug run.</summary>
        private void LogDiagnostics()
        {
            if (
                !config.DebugLog.Value
                || Time.time < nextDiagnostics
                || (
                    rays == loggedRays
                    && rawHits == loggedRawHits
                    && chunkHits == loggedChunkHits
                    && found.Count == loggedFound
                )
            )
            {
                return;
            }

            nextDiagnostics = Time.time + 1f;
            loggedRays = rays;
            loggedRawHits = rawHits;
            loggedChunkHits = chunkHits;
            loggedFound = found.Count;
            log.LogInfo(
                $"Pickaxe fan: {rays} ray(s), {rawHits} hit(s), {chunkHits} mud hit(s), "
                    + $"{found.Count} piece(s) in reach"
            );
        }

        /// <summary>Attack.m_attackMask, built on first use so the game's tags exist.</summary>
        private static int ResolvePlainMask()
        {
            if (plainMask == 0)
            {
                plainMask = LayerMask.GetMask(
                    "Default",
                    "static_solid",
                    "Default_small",
                    "piece",
                    "piece_nonsolid",
                    "character",
                    "character_net",
                    "character_ghost",
                    "hitbox",
                    "character_noenv",
                    "vehicle"
                );
            }

            return plainMask;
        }

        /// <summary>
        /// Attack.m_attackMaskTerrain: the same layers plus the terrain a pickaxe is
        /// allowed to strike.
        /// </summary>
        private static int ResolveTerrainMask()
        {
            if (terrainMask == 0)
            {
                terrainMask = ResolvePlainMask() | LayerMask.GetMask("terrain");
            }

            return terrainMask;
        }
    }
}
