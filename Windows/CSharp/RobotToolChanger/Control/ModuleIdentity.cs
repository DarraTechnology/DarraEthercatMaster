using System;
using System.Globalization;

namespace RobotToolChanger.Control
{
    /// <summary>
    /// 从站在总线上的身份。全部字段来自 SDK 实读（slave.VendorId / ProductId / RevId /
    /// SerialNumber / AliasAddress），本类不缓存、不推断。
    ///
    /// 判断"插回的是同一模块"用 <see cref="SameModule"/>：
    ///   · Vendor/Product/Revision 必须一致；
    ///   · 序列号双方都可读（非 0）时，序列号也必须一致；
    ///   · 序列号不可读（很多模块为 0）时只能证明"同型号"，不能证明"同一件"，
    ///     调用方要把这个差别写进日志，不能冒充成同一件。
    /// </summary>
    internal struct ModuleIdentity : IEquatable<ModuleIdentity>
    {
        public uint VendorId;
        public uint ProductId;
        public uint Revision;
        public uint Serial;
        public ushort Alias;

        /// <summary>全零 = 尚未读到身份（从站不在位 / 元数据未建立），不是一台 VID=0 的设备。</summary>
        public bool IsEmpty
        {
            get { return VendorId == 0u && ProductId == 0u && Revision == 0u && Serial == 0u; }
        }

        /// <summary>型号相同（Vendor + Product + Revision）。不比较序列号。</summary>
        public bool SameModel(ModuleIdentity other)
        {
            return VendorId == other.VendorId
                && ProductId == other.ProductId
                && Revision == other.Revision;
        }

        /// <summary>同一件模块：型号相同，且任一序列号可读时必须相等。</summary>
        public bool SameModule(ModuleIdentity other)
        {
            if (!SameModel(other)) return false;
            if (Serial != 0u && other.Serial != 0u && Serial != other.Serial) return false;
            return true;
        }

        /// <summary>序列号是否可读（决定"同型号"能否升级成"同一件"的判据）。</summary>
        public bool SerialReadable
        {
            get { return Serial != 0u; }
        }

        public bool Equals(ModuleIdentity other)
        {
            return VendorId == other.VendorId
                && ProductId == other.ProductId
                && Revision == other.Revision
                && Serial == other.Serial
                && Alias == other.Alias;
        }

        public override bool Equals(object obj)
        {
            return obj is ModuleIdentity && Equals((ModuleIdentity)obj);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int h = (int)VendorId;
                h = (h * 397) ^ (int)ProductId;
                h = (h * 397) ^ (int)Revision;
                h = (h * 397) ^ (int)Serial;
                h = (h * 397) ^ Alias;
                return h;
            }
        }

        public string ToShortText()
        {
            if (IsEmpty) return "身份未读到";
            string serial = Serial == 0u ? "SN 不可读" : "SN 0x" + Serial.ToString("X8", CultureInfo.InvariantCulture);
            return string.Format(CultureInfo.InvariantCulture,
                "VID 0x{0:X8} / PID 0x{1:X8} / REV 0x{2:X8} / {3}",
                VendorId, ProductId, Revision, serial);
        }

        public override string ToString()
        {
            return ToShortText();
        }
    }
}
