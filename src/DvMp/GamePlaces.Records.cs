using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DvMp.Core.Session;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DvMp
{
    public sealed partial class GamePlaces
    {
        public sealed class Place
        {
            /// <summary>The car ridden (GUID), or null on foot.</summary>
            public string Car;

            /// <summary>Eye position in the car's frame (riders).</summary>
            public float LX, LY, LZ;

            /// <summary>Absolute eye position (always).</summary>
            public float X, Y, Z;

            /// <summary>Heading, degrees, in the car's frame for riders.</summary>
            public float Yaw;

            public string Name;
            public DateTime Left;

            /// <summary>False for a record that only keeps an inventory (the player has not left yet).</summary>
            public bool HasPlace;

            public List<StashedItem> Inventory;

            /// <summary>The prefabs of every item this player has had in it: a starting gift is given once.</summary>
            public List<string> Had;
        }

        // Legacy files are shared by the whole session. Never consult one when the world
        // has its own records, even if those records are empty or cannot be decoded.
        internal static Dictionary<string, Place> ReadRecords(JToken embedded, Func<string> readLegacy)
        {
            Dictionary<string, Place> records;
            if (embedded is JObject expanded)
            {
                // JSON save tools can expand the embedded dictionary. Only accept our shape.
                // In particular, do not silently discard unknown fields on the next snapshot.
                foreach (var entry in expanded.Properties())
                {
                    if (string.IsNullOrEmpty(entry.Name) || !(entry.Value is JObject place) ||
                        !RecognizedRecord(place))
                    {
                        throw new InvalidDataException("Unrecognized expanded DvMp player record.");
                    }
                }
                records = expanded.ToObject<Dictionary<string, Place>>(new JsonSerializer
                {
                    MissingMemberHandling = MissingMemberHandling.Error,
                    MetadataPropertyHandling = MetadataPropertyHandling.Ignore
                });
            }
            else
            {
                if (embedded != null && embedded.Type != JTokenType.String)
                {
                    throw new InvalidDataException($"Invalid DvMp player data in the world save ({embedded.Type}).");
                }
                string json = embedded == null ? readLegacy() : (string)embedded;
                records = JsonConvert.DeserializeObject<Dictionary<string, Place>>(json);
            }
            if (records == null || records.Values.Any(p => p == null ||
                p.Inventory?.Any(item => item == null || string.IsNullOrEmpty(item.Key) || string.IsNullOrEmpty(item.Prefab)) == true))
            {
                throw new InvalidDataException("Invalid DvMp player records.");
            }
            return records;
        }

        private static bool RecognizedRecord(JObject place)
        {
            var hasPlace = place.GetValue(nameof(Place.HasPlace), StringComparison.OrdinalIgnoreCase);
            var inventory = place.GetValue(nameof(Place.Inventory), StringComparison.OrdinalIgnoreCase);
            if (hasPlace != null && hasPlace.Type != JTokenType.Boolean)
                return false;
            // Json.NET binds field names case-insensitively. A second spelling can
            // overwrite an entire inventory, even with MissingMemberHandling.Error.
            if (HasAliases(place))
                return false;
            if (inventory == null || inventory.Type == JTokenType.Null)
                return hasPlace != null;
            if (!(inventory is JArray items) || items.Count > ItemHost.MaxInventory)
                return false;

            // ItemHost indexes by key, so duplicates would silently lose an item.
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var token in items)
            {
                if (!(token is JObject item) || HasAliases(item) ||
                    item[nameof(StashedItem.Key)]?.Type != JTokenType.String ||
                    item[nameof(StashedItem.Prefab)]?.Type != JTokenType.String ||
                    !keys.Add((string)item[nameof(StashedItem.Key)]))
                    return false;
            }
            return true;
        }

        private static bool HasAliases(JObject value) =>
            value.Properties().Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != value.Count;
    }
}
