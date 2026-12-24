using System.Linq;
using System.Collections.Generic;
using DvMp.Core.Geometry;
using DvMp.Core.Session;
using UnityEngine;

namespace DvMp
{
    /// <summary>
    /// The local player's eye position and heading, and a placeholder avatar (body, head, name)
    /// per remote player. The eye, not the controller's pivot, anchors the avatar, so crouching
    /// shows and no prefab geometry is assumed. Avatars have no colliders: they never touch physics.
    /// </summary>
    public sealed class GamePlayers : IPlayerWorld
    {
        private const float EyeHeight = 1.65f;

        private readonly GameWorld world;
        private readonly Dictionary<byte, Avatar> avatars = new Dictionary<byte, Avatar>();

        public GamePlayers(GameWorld world)
        {
            this.world = world;
        }

        public PlayerState CaptureLocal()
        {
            var player = PlayerManager.PlayerTransform;
            var camera = PlayerManager.PlayerCamera;
            if (player == null || camera == null)
            {
                return null;
            }
            var eye = camera.transform.position;
            float pitch = Mathf.DeltaAngle(0, camera.transform.localEulerAngles.x);
            var car = PlayerManager.Car;
            if (car != null && world.TryGetId(car, out var id))
            {
                var frame = CarFrame(car);
                var local = frame.InverseTransformPoint(eye);
                float yaw = (Quaternion.Inverse(frame.rotation) * player.rotation).eulerAngles.y;
                return new PlayerState { Car = id, Position = new Vec3(local.x, local.y, local.z), Yaw = yaw, Pitch = pitch };
            }
            var abs = GameWorld.Absolute(eye);
            return new PlayerState { Car = 0, Position = new Vec3(abs.x, abs.y, abs.z), Yaw = player.rotation.eulerAngles.y, Pitch = pitch };
        }

        public void ShowRemote(byte player, string name, PlayerState s)
        {
            if (!avatars.TryGetValue(player, out var a) || a.Root == null)
            {
                // Gone with the car it rode (destroyed as a child of its interior): its materials too.
                a?.Destroy();
                avatars[player] = a = new Avatar(player, name);
            }
            a.SetName(name);
            var root = a.Root.transform;
            if (s.Car != 0 && world.TryGetCar(s.Car, out var car) && car != null)
            {
                // Riding: a child of the car's interior, so it moves with the cab as drawn here,
                // wherever the game moves the interior in the frame.
                var frame = CarFrame(car);
                if (root.parent != frame)
                {
                    root.SetParent(frame, false);
                }
                root.localPosition = new Vector3(s.Position.X, s.Position.Y, s.Position.Z);
                root.localRotation = Quaternion.Euler(0, s.Yaw, 0);
            }
            else if (s.Car != 0)
            {
                // A car this machine has not spawned (yet): hide rather than guess.
                a.Root.SetActive(false);
                return;
            }
            else
            {
                if (root.parent != null)
                {
                    root.SetParent(null, false);
                    Object.DontDestroyOnLoad(a.Root);
                }
                root.SetPositionAndRotation(GameWorld.ToWorld(s.Position), Quaternion.Euler(0, s.Yaw, 0));
            }
            a.Root.SetActive(true);
            a.Head.localRotation = Quaternion.Euler(s.Pitch, 0, 0);
            a.FaceCamera();
        }

        /// <summary>The frame a rider's place is in: the car's interior (the body's own pose once the game syncs it each LateUpdate).</summary>
        private static Transform CarFrame(TrainCar car) => car.interior != null ? car.interior : car.transform;

        public void RemoveRemote(byte player)
        {
            if (avatars.TryGetValue(player, out var a))
            {
                avatars.Remove(player);
                a.Destroy();
            }
        }

        public void Clear()
        {
            foreach (var id in new List<byte>(avatars.Keys))
            {
                RemoveRemote(id);
            }
        }

        public int Count => avatars.Count;

        /// <summary>Where every other player's avatar is now (world positions).</summary>
        /// <summary>The host's place for this player on joining: the eye goes there (a car's frame if set).</summary>
        public void PlaceLocal(PlayerState s)
        {
            Runner.Instance?.StartCoroutine(Place(s));
        }

        private System.Collections.IEnumerator Place(PlayerState s)
        {
            float giveUp = Time.realtimeSinceStartup + 30;
            while ((PlayerManager.PlayerTransform == null || PlayerManager.PlayerCamera == null) && Time.realtimeSinceStartup < giveUp)
            {
                yield return null;
            }
            var player = PlayerManager.PlayerTransform;
            var camera = PlayerManager.PlayerCamera;
            if (player == null || camera == null)
            {
                Main.Log.Warn("not placed: no player");
                yield break;
            }
            float eye = Mathf.Clamp(camera.transform.position.y - player.position.y, 0.5f, 2.5f);
            var eyePos = new Vector3(s.Position.X, s.Position.Y, s.Position.Z);
            if (s.Car != 0)
            {
                if (!world.TryGetCar(s.Car, out var car) || car == null)
                {
                    Main.Log.Warn($"not placed: car {s.Car} is gone");
                    yield break;
                }
                var at = car.transform.TransformPoint(eyePos) - car.transform.up * eye;
                var rotation = car.transform.rotation * Quaternion.Euler(0, s.Yaw, 0);
                PlayerManager.TeleportPlayer(at, rotation, car.interior, useRotation: true);
                Main.Log.Info($"placed in car {car.ID} by the host");
            }
            else
            {
                var at = eyePos + WorldMover.currentMove - Vector3.up * eye;
                PlayerManager.TeleportPlayer(at, Quaternion.Euler(0, s.Yaw, 0), null, useRotation: true);
                Main.Log.Info($"placed at {s.Position.X:0},{s.Position.Y:0},{s.Position.Z:0} by the host");
            }
        }

        public IEnumerable<Vector3> AvatarEyes() => avatars.Values.Where(a => a.Root != null && a.Root.activeSelf).Select(a => a.Root.transform.position).ToList();

        public Vector3? AvatarEye(byte player) => avatars.TryGetValue(player, out var a) && a.Root != null && a.Root.activeSelf ? a.Root.transform.position : (Vector3?)null;

        private sealed class Avatar
        {
            public readonly GameObject Root;
            public readonly Transform Head;
            private readonly TextMesh label;
            private readonly List<Material> materials = new List<Material>();
            private string shownName;

            /// <summary>Each part's own material copy; destroyed with the avatar, or they would pile up.</summary>
            private void Paint(GameObject part, Color color)
            {
                var m = part.GetComponent<Renderer>().material;
                m.color = color;
                materials.Add(m);
            }

            public void Destroy()
            {
                foreach (var m in materials)
                {
                    if (m != null)
                    {
                        Object.Destroy(m);
                    }
                }
                materials.Clear();
                if (Root != null)
                {
                    Object.Destroy(Root);
                }
            }

            public Avatar(byte id, string name)
            {
                Root = new GameObject($"DvMp avatar {id}");
                Object.DontDestroyOnLoad(Root);
                var body = Part(PrimitiveType.Capsule, Root.transform, new Vector3(0, -EyeHeight / 2 - 0.1f, 0), new Vector3(0.45f, (EyeHeight - 0.2f) / 2, 0.3f));
                Paint(body, Color.HSVToRGB(id * 0.23f % 1f, 0.6f, 0.85f));
                Head = new GameObject("head").transform;
                Head.SetParent(Root.transform, false);
                var skull = Part(PrimitiveType.Sphere, Head, Vector3.zero, Vector3.one * 0.24f);
                Paint(skull, new Color(0.9f, 0.8f, 0.7f));
                // A visor shows where the head points.
                var visor = Part(PrimitiveType.Cube, Head, new Vector3(0, 0, 0.11f), new Vector3(0.18f, 0.06f, 0.04f));
                Paint(visor, Color.black);
                var tag = new GameObject("name");
                tag.transform.SetParent(Root.transform, false);
                tag.transform.localPosition = new Vector3(0, 0.35f, 0);
                label = tag.AddComponent<TextMesh>();
                label.anchor = TextAnchor.LowerCenter;
                label.alignment = TextAlignment.Center;
                label.characterSize = 0.03f;
                label.fontSize = 64;
                var font = Resources.GetBuiltinResource<Font>("Arial.ttf");
                if (font != null)
                {
                    label.font = font;
                    tag.GetComponent<MeshRenderer>().material = font.material;
                }
                SetName(name);
            }

            public void SetName(string name)
            {
                if (name != shownName)
                {
                    shownName = name;
                    label.text = name ?? "?";
                }
            }

            public void FaceCamera()
            {
                var camera = PlayerManager.PlayerCamera;
                if (camera != null)
                {
                    label.transform.rotation = Quaternion.LookRotation(label.transform.position - camera.transform.position, Vector3.up);
                }
            }

            private static GameObject Part(PrimitiveType type, Transform parent, Vector3 position, Vector3 scale)
            {
                var go = GameObject.CreatePrimitive(type);
                Object.DestroyImmediate(go.GetComponent<Collider>());
                go.transform.SetParent(parent, false);
                go.transform.localPosition = position;
                go.transform.localScale = scale;
                return go;
            }
        }
    }
}
