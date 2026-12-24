using System.Collections.Generic;
using System.Linq;
using DV.Booklets;
using DV.CabControls;
using DV.Items;
using DV.Logic.Job;
using DvMp.Api;
using DvMp.Core.Geometry;
using DvMp.Core.Net;
using DvMp.Core.Session;
using HarmonyLib;
using UnityEngine;

namespace DvMp
{
    internal static class GameOverviews
    {
        private const string Channel = "DvMp.overview";
        private const float SendEvery = 0.1f, SettleSeconds = 5f, Glide = 15f, PruneEvery = 10f;
        private const byte HeldFlag = 1, HiddenFlag = 2, FirstFlag = 4;

        private struct Pose
        {
            public byte Flags;
            public byte Origin;
            public ItemPlace Place;
        }

        /// <summary>A card this player moved last: sent while it moves, until it settles.</summary>
        private sealed class Moving
        {
            public float SentAt;
            public float ReleasedAt = -1;
            public bool HiddenSent;
            public Vector3 SentPosition;
            public Quaternion SentRotation;
        }

        private static readonly Dictionary<string, JobOverview> cards = new Dictionary<string, JobOverview>();
        /// <summary>The last place heard (the host's store for joiners), by job ID.</summary>
        private static readonly Dictionary<string, Pose> known = new Dictionary<string, Pose>();
        private static readonly Dictionary<string, Moving> moving = new Dictionary<string, Moving>();
        /// <summary>Cards another player holds: glided to the target, kinematic.</summary>
        private static readonly Dictionary<string, Pose> gliding = new Dictionary<string, Pose>();
        private static readonly HashSet<string> hiddenHere = new HashSet<string>();
        private static readonly Dictionary<string, List<Collider>> pinned = new Dictionary<string, List<Collider>>();
        /// <summary>
        /// Where each card was last told of, sent or applied, in its parent's frame (the moving
        /// origin keeps those still): a free card that drifts from it (knocked, or sliding
        /// slowly, cards-2) is sent again.
        /// </summary>
        private static readonly Dictionary<string, (Transform parent, Vector3 position, Quaternion rotation)> anchor =
            new Dictionary<string, (Transform, Vector3, Quaternion)>();
        /// <summary>When each card was made: one settling onto the table at first is no player's move.</summary>
        private static readonly Dictionary<string, float> born = new Dictionary<string, float>();
        private const float SettleOnTable = 3f;
        private static bool registered;
        private static float pruneAt;

        internal static void Tick()
        {
            if (!DvMpApi.InSession)
            {
                if (registered)
                {
                    Stop();
                }
                return;
            }
            if (!registered)
            {
                registered = true;
                DvMpApi.RegisterHandler(Channel, OnMessage);
                DvMpApi.RegisterHostHandler(Channel, OnHostMessage);
                DvMpApi.PlayerJoined += OnPlayerJoined;
                // Cards made before the session (a host that was alone) are offered as they lie.
                foreach (var card in Object.FindObjectsOfType<JobOverview>())
                {
                    Created(card);
                }
            }
            float now = Time.unscaledTime;
            foreach (var pair in cards.ToList())
            {
                var card = pair.Value;
                if (card == null)
                {
                    cards.Remove(pair.Key);
                    moving.Remove(pair.Key);
                    gliding.Remove(pair.Key);
                    hiddenHere.Remove(pair.Key);
                    pinned.Remove(pair.Key);
                    anchor.Remove(pair.Key);
                    born.Remove(pair.Key);
                    continue;
                }
                Hold(pair.Key, card);
                TickCard(pair.Key, card, now);
            }
            if (DvMpApi.IsHost && now >= pruneAt)
            {
                pruneAt = now + PruneEvery;
                Prune();
            }
        }

        private static void TickCard(string jobId, JobOverview card, float now)
        {
            var item = card.GetComponent<ItemBase>();
            if (item == null)
            {
                return;
            }
            if (item.IsGrabbed())
            {
                gliding.Remove(jobId);
                Unpin(jobId, item);
                if (!moving.TryGetValue(jobId, out var m))
                {
                    moving[jobId] = m = new Moving();
                }
                m.ReleasedAt = -1;
                m.HiddenSent = false;
                if (now - m.SentAt >= SendEvery)
                {
                    Send(jobId, card, HeldFlag, m, now);
                }
                return;
            }
            if (!card.gameObject.activeSelf)
            {
                // Pocketed here (a card hidden for another player is not this player's to tell of).
                if (!hiddenHere.Contains(jobId) && moving.TryGetValue(jobId, out var pocketed) && !pocketed.HiddenSent)
                {
                    pocketed.HiddenSent = true;
                    Send(jobId, card, HiddenFlag, pocketed, now);
                }
                return;
            }
            if (moving.TryGetValue(jobId, out var put))
            {
                if (put.ReleasedAt < 0)
                {
                    put.ReleasedAt = now;
                }
                var t = card.transform;
                bool moved = (t.position - put.SentPosition).sqrMagnitude > 0.0001f || Quaternion.Angle(t.rotation, put.SentRotation) > 1f;
                var rb = item.ItemRigidbody;
                bool settled = rb == null || rb.isKinematic || rb.IsSleeping();
                if ((moved || put.HiddenSent) && now - put.SentAt >= SendEvery)
                {
                    put.HiddenSent = false;
                    Send(jobId, card, 0, put, now);
                }
                if ((settled && now - put.ReleasedAt > 0.5f) || now - put.ReleasedAt > SettleSeconds)
                {
                    Send(jobId, card, 0, put, now);
                    moving.Remove(jobId);
                }
                return;
            }
            if (!gliding.ContainsKey(jobId) && !pinned.ContainsKey(jobId) && Knocked(jobId, card, item))
            {
                // Moved here by the game's physics (another card dropped on it, a cab's motion): this game tells.
                moving[jobId] = new Moving { ReleasedAt = now };
                return;
            }
            if (gliding.TryGetValue(jobId, out var target) && Resolve(target.Place, out var parent, out var position, out var rotation) && card.transform.parent == parent)
            {
                float k = 1f - Mathf.Exp(-Glide * Time.unscaledDeltaTime);
                card.transform.localPosition = Vector3.Lerp(card.transform.localPosition, position, k);
                card.transform.localRotation = Quaternion.Slerp(card.transform.localRotation, rotation, k);
            }
        }

        private static bool Knocked(string jobId, JobOverview card, ItemBase item)
        {
            var rb = item.ItemRigidbody;
            if (rb == null || rb.isKinematic || !anchor.TryGetValue(jobId, out var was)
                || (born.TryGetValue(jobId, out var at) && Time.unscaledTime - at < SettleOnTable))
            {
                return false;
            }
            var t = card.transform;
            return t.parent == was.parent
                && ((t.localPosition - was.position).sqrMagnitude > 0.02f * 0.02f || Quaternion.Angle(t.localRotation, was.rotation) > 3f);
        }

        private static void Anchor(string jobId, JobOverview card)
        {
            var t = card.transform;
            anchor[jobId] = (t.parent, t.localPosition, t.localRotation);
        }

        /// <summary>
        /// Keeps a pinned card kinematic where it was put: the game turns some bodies dynamic again
        /// on its own, and a card whose colliders are triggers then falls through everything
        /// (cards-3: every card on the guest's table 95 m down).
        /// </summary>
        private static void Hold(string jobId, JobOverview card)
        {
            if (!pinned.ContainsKey(jobId) || gliding.ContainsKey(jobId))
            {
                return;
            }
            var rb = card.GetComponent<ItemBase>()?.ItemRigidbody;
            if (rb == null || rb.isKinematic)
            {
                return;
            }
            rb.velocity = Vector3.zero;
            rb.angularVelocity = Vector3.zero;
            rb.isKinematic = true;
            if (anchor.TryGetValue(jobId, out var at) && card.transform.parent == at.parent)
            {
                card.transform.localPosition = at.position;
                card.transform.localRotation = at.rotation;
            }
        }

        private static void Pin(string jobId, ItemBase item)
        {
            var rb = item.ItemRigidbody;
            if (rb == null)
            {
                return;
            }
            rb.velocity = Vector3.zero;
            rb.angularVelocity = Vector3.zero;
            rb.isKinematic = true;
            if (!pinned.ContainsKey(jobId))
            {
                var solid = item.GetComponentsInChildren<Collider>(true)
                    .Where(c => c != null && c.attachedRigidbody == rb && !c.isTrigger && !(c is MeshCollider mesh && !mesh.convex)).ToList();
                foreach (var c in solid)
                {
                    c.isTrigger = true;
                }
                pinned[jobId] = solid;
            }
        }

        private static void Unpin(string jobId, ItemBase item)
        {
            if (!pinned.TryGetValue(jobId, out var solid))
            {
                return;
            }
            pinned.Remove(jobId);
            foreach (var c in solid.Where(c => c != null))
            {
                c.isTrigger = false;
            }
            if (item != null && item.ItemRigidbody != null && !item.IsGrabbed())
            {
                item.ItemRigidbody.isKinematic = false;
            }
        }

        /// <summary>A card made here (the game's station, or a chain loaded from the host): put where its job's card is elsewhere, or tell its place.</summary>
        internal static void Created(JobOverview card)
        {
            if (card == null || card.job == null || !DvMpApi.InSession)
            {
                return;
            }
            string jobId = card.job.ID;
            if (!cards.TryGetValue(jobId, out var had) || had != card)
            {
                born[jobId] = Time.unscaledTime;
            }
            cards[jobId] = card;
            Anchor(jobId, card);
            if (known.TryGetValue(jobId, out var pose))
            {
                Apply(jobId, card, pose);
                return;
            }
            var m = new Moving();
            Send(jobId, card, FirstFlag, m, Time.unscaledTime);
        }

        private static void Send(string jobId, JobOverview card, byte flags, Moving m, float now)
        {
            m.SentAt = now;
            m.SentPosition = card.transform.position;
            m.SentRotation = card.transform.rotation;
            Anchor(jobId, card);
            var pose = new Pose { Flags = flags, Origin = DvMpApi.LocalPlayerId, Place = PlaceOf(card) };
            var payload = Write(jobId, pose);
            if (DvMpApi.IsHost)
            {
                if ((flags & FirstFlag) != 0 && known.ContainsKey(jobId))
                {
                    return;
                }
                known[jobId] = pose;
                DvMpApi.SendToOthers(Channel, payload, reliable: true);
            }
            else
            {
                DvMpApi.SendToHost(Channel, payload, reliable: true);
            }
        }

        private static byte[] Write(string jobId, Pose pose)
        {
            var w = new NetWriter();
            w.String(jobId);
            w.Byte(pose.Flags);
            w.Byte(pose.Origin);
            pose.Place.Write(w);
            return w.ToArray();
        }

        private static bool Read(byte[] payload, out string jobId, out Pose pose)
        {
            try
            {
                var r = new NetReader(payload);
                jobId = r.String();
                pose = new Pose { Flags = r.Byte(), Origin = r.Byte(), Place = ItemPlace.Read(r) };
                return !string.IsNullOrEmpty(jobId);
            }
            catch (System.Exception e)
            {
                Main.Log.Warn($"job card: a malformed place ({e.Message})");
                jobId = null;
                pose = default;
                return false;
            }
        }

        /// <summary>On the host: a guest's card moved, or its first place (kept only if the host has none; else the guest gets the host's).</summary>
        private static void OnHostMessage(byte player, byte[] payload)
        {
            if (!Read(payload, out var jobId, out var pose))
            {
                return;
            }
            pose.Origin = player;
            if ((pose.Flags & FirstFlag) != 0 && known.TryGetValue(jobId, out var have))
            {
                DvMpApi.SendToPlayer(player, Channel, Write(jobId, have), reliable: true);
                return;
            }
            known[jobId] = pose;
            if (cards.TryGetValue(jobId, out var card) && card != null)
            {
                Apply(jobId, card, pose);
            }
            DvMpApi.SendToOthers(Channel, Write(jobId, pose), reliable: true);
        }

        /// <summary>From the host: a card's place as another player left it (this player's own come back and are skipped).</summary>
        private static void OnMessage(byte player, byte[] payload)
        {
            if (DvMpApi.IsHost || !Read(payload, out var jobId, out var pose))
            {
                return;
            }
            known[jobId] = pose;
            if (pose.Origin == DvMpApi.LocalPlayerId && (pose.Flags & FirstFlag) == 0)
            {
                return;
            }
            if (cards.TryGetValue(jobId, out var card) && card != null)
            {
                Apply(jobId, card, pose);
            }
        }

        private static void OnPlayerJoined(DvMp.Api.PlayerInfo player)
        {
            if (!DvMpApi.IsHost)
            {
                return;
            }
            foreach (var pair in known)
            {
                DvMpApi.SendToPlayer(player.Id, Channel, Write(pair.Key, pair.Value), reliable: true);
            }
        }

        private static void Apply(string jobId, JobOverview card, Pose pose)
        {
            var item = card.GetComponent<ItemBase>();
            if (item == null || item.IsGrabbed())
            {
                return;
            }
            if (!card.gameObject.activeSelf && !hiddenHere.Contains(jobId))
            {
                // In this player's pocket: theirs wins here.
                return;
            }
            moving.Remove(jobId);
            var rb = item.ItemRigidbody;
            if ((pose.Flags & HiddenFlag) != 0)
            {
                gliding.Remove(jobId);
                hiddenHere.Add(jobId);
                card.gameObject.SetActive(false);
                return;
            }
            bool wasHidden = hiddenHere.Remove(jobId);
            if (!Resolve(pose.Place, out var parent, out var position, out var rotation))
            {
                return;
            }
            if (card.transform.parent != parent)
            {
                var reparenting = item.GetComponent<ItemReparentingBase>();
                var car = parent != WorldMover.OriginShiftParent ? TrainCar.Resolve(parent.gameObject) : null;
                if (reparenting != null)
                {
                    reparenting.ParentItemExternal(parent, car != null ? car.rb : null);
                }
                else
                {
                    card.transform.SetParent(parent, true);
                }
            }
            bool held = (pose.Flags & HeldFlag) != 0;
            if (!held || wasHidden || !gliding.ContainsKey(jobId))
            {
                card.transform.localPosition = position;
                card.transform.localRotation = rotation;
            }
            if (wasHidden)
            {
                card.gameObject.SetActive(true);
            }
            Pin(jobId, item);
            if (held)
            {
                gliding[jobId] = pose;
                return;
            }
            gliding.Remove(jobId);
            Anchor(jobId, card);
        }

        private static ItemPlace PlaceOf(JobOverview card)
        {
            var t = card.transform;
            var car = TrainCar.Resolve(card.gameObject);
            if (car != null && car.interior != null && DvMpApi.TryGetNetId(car, out var carId))
            {
                var local = car.interior.InverseTransformPoint(t.position);
                var rot = Quaternion.Inverse(car.interior.rotation) * t.rotation;
                return new ItemPlace { Car = carId, Position = new Vec3(local.x, local.y, local.z), Rotation = new Quat(rot.x, rot.y, rot.z, rot.w) };
            }
            var abs = GameWorld.Absolute(t.position);
            var r = t.rotation;
            return new ItemPlace { Position = new Vec3(abs.x, abs.y, abs.z), Rotation = new Quat(r.x, r.y, r.z, r.w) };
        }

        /// <summary>A place as a parent and a pose in it: a car's interior, else the world's moving origin.</summary>
        private static bool Resolve(ItemPlace place, out Transform parent, out Vector3 position, out Quaternion rotation)
        {
            rotation = new Quaternion(place.Rotation.X, place.Rotation.Y, place.Rotation.Z, place.Rotation.W);
            if (place.Car != 0)
            {
                if (DvMpApi.TryGetCar(place.Car, out var car) && car != null && car.interior != null)
                {
                    parent = car.interior;
                    position = new Vector3(place.Position.X, place.Position.Y, place.Position.Z);
                    return true;
                }
                parent = null;
                position = default;
                return false;
            }
            parent = WorldMover.OriginShiftParent;
            var scene = new Vector3(place.Position.X, place.Position.Y, place.Position.Z) + WorldMover.currentMove;
            position = parent != null ? parent.InverseTransformPoint(scene) : scene;
            rotation = parent != null ? Quaternion.Inverse(parent.rotation) * rotation : rotation;
            return true;
        }

        /// <summary>On the host: forgets the places of jobs no longer on offer (taken, expired).</summary>
        private static void Prune()
        {
            var offered = new HashSet<string>(StationController.allStations
                .Where(s => s != null && s.logicStation != null)
                .SelectMany(s => s.logicStation.availableJobs)
                .Select(j => j.ID));
            foreach (var jobId in known.Keys.Where(id => !offered.Contains(id) && !cards.ContainsKey(id)).ToList())
            {
                known.Remove(jobId);
            }
        }

        internal static void Stop()
        {
            if (registered)
            {
                DvMpApi.UnregisterHandler(Channel);
                DvMpApi.UnregisterHostHandler(Channel);
                DvMpApi.PlayerJoined -= OnPlayerJoined;
                registered = false;
            }
            foreach (var pair in cards)
            {
                if (pair.Value == null)
                {
                    continue;
                }
                if (hiddenHere.Contains(pair.Key))
                {
                    pair.Value.gameObject.SetActive(true);
                }
                Unpin(pair.Key, pair.Value.GetComponent<ItemBase>());
            }
            cards.Clear();
            known.Clear();
            moving.Clear();
            gliding.Clear();
            hiddenHere.Clear();
            pinned.Clear();
            anchor.Clear();
            born.Clear();
        }

        /// <summary>Every card the game makes, whoever's station or chain makes it.</summary>
        [HarmonyPatch(typeof(BookletCreator_JobOverview), nameof(BookletCreator_JobOverview.Create), typeof(Job), typeof(Vector3), typeof(Quaternion), typeof(Transform))]
        private static class CardMade
        {
            private static void Postfix(JobOverview __result) => Created(__result);
        }
    }
}
