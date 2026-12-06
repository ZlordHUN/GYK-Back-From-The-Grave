using System;
using System.Reflection;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Explicit schema for the exact NativeInfo bytes emitted by the native
    /// initial slot allocator. This is descriptive metadata only; it carries
    /// no manifest or install authority.
    /// </summary>
    internal static class NativeBootstrapNativeInfoFormat2
    {
        internal const ushort InfoFormatVersion = 2;
        internal const int MaxInfoBytes = 64 * 1024;

        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);
        private static readonly NativeSaveBinaryPreflight.TypeShape Shape = CreateShape();

        internal static bool IsExact(byte[] exactBytes, out string error)
        {
            error = "native bootstrap metadata is missing or exceeds its bound";
            if (exactBytes == null || exactBytes.Length == 0 ||
                exactBytes.Length > MaxInfoBytes)
                return false;

            string json;
            try { json = StrictUtf8.GetString(exactBytes); }
            catch (DecoderFallbackException)
            {
                error = "native bootstrap metadata is not strict UTF-8";
                return false;
            }
            catch (Exception)
            {
                error = "native bootstrap metadata could not be decoded";
                return false;
            }

            if (!NativeSaveJsonPreflight.TryValidate(json, Shape, out error))
                return false;
            return IsExactSlotSchema(out error);
        }

        private static NativeSaveBinaryPreflight.TypeShape CreateShape()
        {
            var shape = new NativeSaveBinaryPreflight.TypeShape { Name = "SaveSlotData" };
            if (!Add(shape, "stats", NativeSaveBinaryPreflight.Kind.String, allowNull: true) ||
                !Add(shape, "real_time", NativeSaveBinaryPreflight.Kind.String, allowNull: true) ||
                !Add(shape, "game_time", NativeSaveBinaryPreflight.Kind.Single) ||
                !Add(shape, "version", NativeSaveBinaryPreflight.Kind.Single))
                return null;
            return shape;
        }

        private static bool Add(NativeSaveBinaryPreflight.TypeShape shape, string name,
            NativeSaveBinaryPreflight.Kind kind, bool allowNull = false) =>
            shape != null && shape.TryAddField(new NativeSaveBinaryPreflight.FieldShape
            {
                Name = name,
                Hash = NativeSaveBinaryPreflight.StableHash(name),
                Kind = kind,
                AllowNull = allowNull
            });

        private static bool IsExactSlotSchema(out string error)
        {
            error = "native save-slot metadata type has changed";
            FieldInfo[] fields = typeof(SaveSlotData).GetFields(
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (fields.Length != 6 || typeof(SaveSlotData).BaseType != typeof(object))
                return false;

            return IsField(fields, "stats", typeof(string), serialized: true) &&
                IsField(fields, "real_time", typeof(string), serialized: true) &&
                IsField(fields, "game_time", typeof(float), serialized: true) &&
                IsField(fields, "version", typeof(float), serialized: true) &&
                IsField(fields, "filename_no_extension", typeof(string), serialized: false) &&
                IsField(fields, "linked_save", typeof(GameSave), serialized: false);
        }

        private static bool IsField(FieldInfo[] fields, string name, Type type,
            bool serialized)
        {
            foreach (FieldInfo field in fields)
            {
                if (!string.Equals(field.Name, name, StringComparison.Ordinal)) continue;
                return field.DeclaringType == typeof(SaveSlotData) && field.IsPublic &&
                    field.FieldType == type &&
                    field.IsDefined(typeof(NonSerializedAttribute), inherit: false) != serialized;
            }
            return false;
        }
    }
}
