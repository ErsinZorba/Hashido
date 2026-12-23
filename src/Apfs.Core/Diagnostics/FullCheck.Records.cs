using Apfs.Container;
using Apfs.Util;
using Apfs.Volume;

namespace Apfs.Diagnostics;

public static partial class FullCheck
{
    /// <summary>
    /// Tam denetimin dosya sistemi nesnesi (dosya, klasör, bağ, öbür) başına tuttuğu bellek, bayt, nesne başına bir veri extent'i
    /// dahil. 1.9.1'de 1024 (100 000 dosyalı 1 GB görüntü). 1.9.5 (düz tablolar): 1 milyon dolu dosyalı 1,5 TB görüntüde
    /// CLI'nin denetimi bitirdiği en küçük GC yığın sınırı 357 MiB (önceki düzen 1059 MiB — 1024'lük tahminin de üstünde;
    /// <c>fixtures/p191/heap.py</c>, <c>fixtures/p195/s14-heap-1m*.txt</c>) → blok kümesi (~50 MiB) çıkınca ~322 B/nesne, adlar
    /// 35 bayt (inode'da ve dizin girdisinde iki kez tutulur). Uzun adlar için payla 512.
    /// </summary>
    internal const long BytesPerObject = 512;

    /// <summary>
    /// Nesne başına dört kaydın (inode, dizin girdisi, dstream, bir extent — <see cref="BytesPerObject"/>'e dahil) ötesindeki her fs
    /// ağacı kaydının payı, bayt: parçalı dosyanın fazladan extent'i (extent 24 + fiziksel kayıt ~36 + süpürme olayları 32 + parça ~36).
    /// </summary>
    internal const long BytesPerExtraRecord = 128;

    /// <summary>Bütçe tavanı (1.9.5; önce 2 GiB): 8 GiB.</summary>
    internal const long MaxBudget = 8L << 30;

    /// <summary>
    /// <see cref="BytesPerObject"/>'in tuttuğu ad başına pay, bayt (nesne başına iki ad: inode NAME + dizin girdisi; ölçülen ortalama 35 +
    /// 512'nin 190 baytlık payının yarısı). 1.9.6: Windows 765 bayta dek ad yazar; adlar bu paydan taşınca tahmin tutmaz →
    /// denetim adları sayarak bütçeyi korur (<see cref="OverBudgetException"/>).
    /// </summary>
    internal const long NameAllowanceBytes = 130;

    /// <summary>Bu denetimde adların paydan taşabileceği bayt (bütçe − tahmin); null = sınır yok (CLI, testler).</summary>
    private static readonly AsyncLocal<long?> NameSlack = new();

    /// <summary>
    /// Kapının bütçesiyle çalışan denetimde adlar paydan bütçeyi aşacak kadar taşınca (1.9.6: uzun adlı milyonlarca dosya
    /// tahmini ~3,5 kat aşabilirdi) denetim belleği tüketmeden durur; kapı bunu tahminin aşılması gibi <c>Gate.TooManyFiles</c> ile reddeder.
    /// <see cref="ApfsException"/> DEĞİL: denetimin "okunamayan yapı" yakalayıcılarına düşmez.
    /// </summary>
    public sealed class OverBudgetException() : Exception("full check memory budget exceeded by long names");

    /// <summary>Ad arenası büyüdükçe: adların paydan taşan baytı bütçeyi aşıyorsa durur.</summary>
    private static void CheckNameBudget(long nameBytes, long names)
    {
        if (NameSlack.Value is long slack && nameBytes - names * NameAllowanceBytes > slack) throw new OverBudgetException();
    }

    private static readonly AsyncLocal<long?> BudgetForTest = new();

    /// <summary>Yalnız testler: bu akışta bütçe (null = gerçek).</summary>
    internal static void SetMemoryBudgetForTest(long? bytes) => BudgetForTest.Value = bytes;

    /// <summary>
    /// Tam denetimin bellek tahmini ve bütçesi. Tahmin: en büyük birimin (birimler sırayla denetlenir; bir birimin kayıtları
    /// sonrakine geçince bırakılır) süper bloğu sayaçlarından nesne sayısı (dosya + klasör + sembolik bağ + öbür) ×
    /// <see cref="BytesPerObject"/> + nesne başına dördü aşan fs ağacı kaydı (kökün <c>bt_key_count</c>'u; parçalı dosyalar) ×
    /// <see cref="BytesPerExtraRecord"/> + kapsayıcının blok kümesi (blok / 8). Şifreli birimin fs ağacı kökü anahtarsız okunmaz:
    /// orada yalnız nesne sayısı. Bütçe (1.9.5): min(8 GiB, toplam fiziksel bellek / 4, O AN boş fiziksel bellek / 2) — yalnız
    /// toplama bakılsaydı dolu makinede hizmet sayfalamaya girip öbür disklerin sürücülerini de yavaşlatabilirdi. Kapı tahmin
    /// bütçeyi aşarsa tam denetimi hiç başlatmaz (milyonlarca dosyalı diskte hizmet belleği tüketip donmasın); tahmin tutmaz da
    /// bellek biterse kapı çağrısının genel catch'i reddeder. CLI uyarıp yine dener.
    /// </summary>
    public static (long Needed, long Budget) MemoryEstimate(ApfsContainer c) => (EstimateNeeded(c), BudgetForTest.Value ?? Budget());

    private static long EstimateNeeded(ApfsContainer c)
    {
        ulong needed = 0;
        foreach (ulong oid in c.Superblock.FsOids)
        {
            try
            {
                var v = c.Reader.ReadObject(c.Omap.Resolve(oid, c.Xid).Paddr, ApfsConstants.TypeFs, oid);
                ulong objects = 0;
                for (int off = 184; off <= 208; off += 8) objects = SatAdd(objects, Bin.U64(v, off));
                ulong extra = FsRecordCount(c, v) is ulong records && records / 4 > objects ? records - SatMul(objects, 4) : 0;
                needed = Math.Max(needed, SatAdd(SatMul(objects, BytesPerObject), SatMul(extra, BytesPerExtraRecord)));
            }
            catch (ApfsException e) when (e.Code is not ApfsErrorCode.IoError) { } // okunamayan birimi tam denetim bildirir
        }
        needed = SatAdd(needed, c.Superblock.BlockCount / 8);
        return (long)Math.Min(needed, long.MaxValue);
    }

    /// <summary>Birimin fs ağacındaki kayıt sayısı (kökün btree_info_t'si, <c>bt_key_count</c>); kök şifreli ya da okunamıyorsa null.</summary>
    private static ulong? FsRecordCount(ApfsContainer c, byte[] apsb)
    {
        try
        {
            var root = new ObjectMap(c.Reader, Bin.U64(apsb, 128)).Resolve(Bin.U64(apsb, 136), c.Xid);
            if (root.IsEncrypted) return null;
            var node = c.Reader.ReadObject(root.Paddr, ApfsConstants.TypeBTree);
            return Bin.U64(node, node.Length - ApfsConstants.BTreeInfoSize + 24);
        }
        catch (ApfsException e) when (e.Code is not ApfsErrorCode.IoError) { return null; }
    }

    /// <summary>
    /// min(<see cref="MaxBudget"/>, toplam fiziksel / 4, boş fiziksel / 2). Boş bellek GC'nin ölçümünden; uzun süre boşta kalan
    /// hizmette son ölçüm saatler öncesinin olabilir → önce bir gen0 toplama (birkaç ms) taze ölçüm alır.
    /// </summary>
    private static long Budget()
    {
        GC.Collect(0, GCCollectionMode.Forced, blocking: true);
        var info = GC.GetGCMemoryInfo();
        long total = info.TotalAvailableMemoryBytes;
        long free = Math.Max(0, total - info.MemoryLoadBytes);
        return Math.Min(MaxBudget, Math.Min(total / 4, free / 2));
    }

    private static ulong SatMul(ulong a, long b) => b != 0 && a > ulong.MaxValue / (ulong)b ? ulong.MaxValue : a * (ulong)b;

    private static ulong SatAdd(ulong a, ulong b) => a > ulong.MaxValue - b ? ulong.MaxValue : a + b;

    /// <summary>
    /// Dosya sistemi kayıtlarının apfsck'ten alınan biçim kuralları (1.9.1; apfsck inode.c parse_inode_xfields,
    /// check_xfield_flags, parse_inode_record; xattr.c parse_decmpfs; compress.c; extents.c crypto_state başvuruları). Yazıcı bu
    /// kayıtları çözüp yeniden yazar ya da onlara göre karar verir: biçimi bozuk xfield blob'u yanlış adı/veri akışını okutur,
    /// sıkıştırma bayrağı ile decmpfs uyuşmazsa dosya "sıkıştırılmış" sanılır ya da sanılmaz, şifresiz birimde crypto_id'li extent
    /// şifre çözülmeye kalkışılan veridir. Kural başına ilk 5 kayıt adıyla, fazlası toplamla yazılır.
    /// </summary>
    private sealed class RecordRules(string label, bool encrypted, CheckReport r)
    {
        private const ulong CryptoUnassigned = ulong.MaxValue;
        private const ulong InodeWasCloned = 0x10, InodeIsSparse = 0x200, InodeHasPurgeableFlags = 0x02000000;
        private const uint BsdCompressed = 0x20;
        private const ushort XattrEmbedded = 0x2;
        private const byte XfReserved = 0x04 | 0x40 | 0x80, XfUser = 0x10, XfSystem = 0x20;
        private const byte XfDoNotCopy = 0x02, XfChildrenInherit = 0x08;

        private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);
        private readonly HashSet<ulong> _decmpfs = [], _compressed = [];

        private void Report(string key, string text, string? sub = null)
        {
            int n = _counts.GetValueOrDefault(key) + 1;
            _counts[key] = n;
            if (n <= 5) r.Error(text, sub);
        }

        /// <summary>Alt nedenin rapor kodu: "type 17" → "Type17", "count 0" → "Count0" (yalnız harf/rakam).</summary>
        private static string SubCode(string why) =>
            string.Concat(why.Split(' ').Select(p => char.ToUpperInvariant(p[0]) + p[1..]));

        /// <summary>
        /// Kural başına toplamlar (5'i aşanlar). <paramref name="hasInode"/>: kimliğin inode'u var mı (1.9.5).
        /// decmpfs özniteliği olup sıkıştırılmış işaretli OLMAYAN dosya UYARIDIR: okuyucu ve yazıcı sıkıştırmaya yalnız inode bayrağından
        /// karar verir (dosya düz okunur ve yazılır; öznitelik olduğu gibi kalır, silinince inode'la gider) ve sahada macOS'un yazdığı
        /// diskte görüldü (yarım kalmış sıkıştırma izi). Sahibinin inode'u HİÇ yoksa başka kural yakalamıyor: hata kalır.
        /// </summary>
        public void Finish(Func<ulong, bool> hasInode)
        {
            foreach (ulong id in _compressed)
                if (!_decmpfs.Contains(id)) Report("Check.CompressedNoDecmpfs", CoreText.T("Check.CompressedNoDecmpfs", label, id));
            int warned = 0;
            foreach (ulong id in _decmpfs)
            {
                if (_compressed.Contains(id)) continue;
                string text = CoreText.T("Check.DecmpfsNotCompressed", label, id);
                if (!hasInode(id)) Report("Check.DecmpfsNotCompressed", text);
                else if (++warned <= 5) r.Warnings.Add(text);
            }
            if (warned > 5) r.Warnings.Add(CoreText.T("Check.RuleTotal", label, "Check.DecmpfsNotCompressed", warned));
            foreach (var (key, n) in _counts)
                if (n > 5) r.Error(CoreText.T("Check.RuleTotal", label, key, n));
        }

        /// <summary>Inode kaydı: xfield düzeni, bayrak ↔ xfield, sıkıştırılmamış boy alanı, veri akışının crypto_id'si.</summary>
        public void Inode(ulong id, Inode ino, byte[] v)
        {
            if ((ino.BsdFlags & BsdCompressed) != 0) _compressed.Add(id);
            if (!ino.HasUncompressedSize && ino.UncompressedSize != 0)
                Report("Check.UncompressedSizeWithoutFlag", CoreText.T("Check.UncompressedSizeWithoutFlag", label, id));
            if (XFieldProblem(v, out var types, out ulong cryptoId) is { } why)
            {
                Report("Check.InodeXFields", CoreText.T("Check.InodeXFields", label, id, why), SubCode(why));
                return;
            }
            if (types.Contains(InodeXField.SparseBytes) != ((ino.InternalFlags & InodeIsSparse) != 0)
                || types.Contains(15) != ((ino.InternalFlags & InodeHasPurgeableFlags) != 0))
                Report("Check.InodeXFieldFlags", CoreText.T("Check.InodeXFieldFlags", label, id));
            if (!encrypted && cryptoId is not (0 or CryptoSwId)
                && !(cryptoId == CryptoUnassigned && (ino.InternalFlags & InodeWasCloned) != 0))
                Report("Check.CryptoIdOnPlain", CoreText.T("Check.CryptoIdOnPlain", label, id, cryptoId));
        }

        /// <summary>Öznitelik kaydı: decmpfs'in sahibi; şifresiz birimde öznitelik veri akışının crypto_id'si.</summary>
        public void Xattr(ulong owner, byte[] key, byte[] val)
        {
            if (key.Length >= 10 && Bin.Utf8Z(Bin.Slice(key, 10, key.Length - 10)) == "com.apple.decmpfs") _decmpfs.Add(owner);
            // Ya gömülü ya veri akışı (apfsck xattr.c): ikisi de ya da hiçbiri olursa yazıcı silerken başka nesnenin akışını sanabilir
            if (val.Length >= 2 && (Bin.U16(val, 0) & (ApfsVolume.XattrDataStream | XattrEmbedded)) is not (ApfsVolume.XattrDataStream or XattrEmbedded))
                Report("Check.XattrKind", CoreText.T("Check.XattrKind", label, owner));
            if (!encrypted && val.Length >= 4 + 32 && (Bin.U16(val, 0) & ApfsVolume.XattrDataStream) != 0
                && Bin.U64(val, 4 + 24) is not (0 or CryptoSwId) and var c)
                Report("Check.CryptoIdOnPlain", CoreText.T("Check.CryptoIdOnPlain", label, owner, c));
        }

        /// <summary>Dosya extent'i: şifresiz birimde crypto_id 0 (ya da CRYPTO_SW_ID) olmalı.</summary>
        public void Extent(ulong streamId, byte[] val)
        {
            if (!encrypted && val.Length >= 24 && Bin.U64(val, 16) is not (0 or CryptoSwId) and var c)
                Report("Check.CryptoIdOnPlain", CoreText.T("Check.CryptoIdOnPlain", label, streamId, c));
        }

        /// <summary>crypto_state kaydı: şifresiz birimde olamaz.</summary>
        public void CryptoState(ulong id)
        {
            if (!encrypted) Report("Check.CryptoStateOnPlain", CoreText.T("Check.CryptoStateOnPlain", label, id));
        }

        /// <summary>
        /// Kullanılan boy tutmuyorsa yerleşimin hangisi olduğu (1.9.9). Yalnız rapor içindir: hepsi reddir.
        /// </summary>
        /// <param name="blob">Alan başlıkları ve değerleri; <paramref name="len"/>: değer alanının boyu.</param>
        private static string UsedProblem(ReadOnlySpan<byte> blob, int count, int used, int len)
        {
            int raw = 0, walked = 0; // alan boylarının toplamı; 8'e yuvarlanarak
            for (int i = 0; i < count; i++)
            {
                int size = Bin.U16(blob, i * 4 + 2);
                raw += size;
                walked += (size + 7) / 8 * 8;
            }
            if (used == len + 4 * count) return "used headers";
            if (used < len && walked == used) return blob[(4 * count + used)..].ContainsAnyExcept((byte)0) ? "used tail" : "used slack";
            return used == raw ? "used raw" : walked == len ? "used counter" : used > len ? "used over" : "used";
        }

        /// <summary>
        /// xf_blob düzeni (apfsck parse_inode_xfields): en az bir alan; kullanılan veri boyu kalanla aynı; ayrılmış bayrak yok, hem
        /// kullanıcı hem çekirdek bayrağı yok; tür tanınıyor (ayrılmış 6, 9, 12 değil), her tür bir kez; boy türünden (ad NUL'a dek),
        /// bilinen türlerde bayraklar sabit; alanlar (dolgularıyla) değeri tam doldurur. Sorun yoksa null. Dolgunun SIFIR olması
        /// denetlenmez (1.9.4): macOS sıfır olmayan dolgu yazabiliyor (saha), kural Apple'ın belgesinde yok ve yazıcıyı etkilemez
        /// (dokunduğu inode'u sıfır dolguyla yeniden kodlar).
        /// </summary>
        private static string? XFieldProblem(byte[] v, out HashSet<byte> types, out ulong cryptoId)
        {
            types = [];
            cryptoId = 0;
            const int Base = 92;
            if (v.Length <= Base) return null;
            int len = v.Length - Base - 4;
            if (len < 0) return "blob";
            int count = Bin.U16(v, Base), used = Bin.U16(v, Base + 2);
            if (count == 0) return "count 0";
            len -= count * 4;
            if (len < 0) return "count";
            if (used != len) return UsedProblem(v.AsSpan(Base + 4), count, used, len);
            int val = Base + 4 + count * 4;
            for (int i = 0; i < count; i++)
            {
                int h = Base + 4 + i * 4;
                byte type = v[h], flags = v[h + 1];
                int size = Bin.U16(v, h + 2);
                if ((flags & XfReserved) != 0 || ((flags & XfUser) != 0 && (flags & XfSystem) != 0)) return $"flags {type}";
                int expect = type switch
                {
                    InodeXField.SnapXid or InodeXField.DeltaTreeOid or InodeXField.PrevFsize or InodeXField.DirStatsKey
                        or InodeXField.SparseBytes or 15 or 16 => 8,
                    InodeXField.DocumentId or InodeXField.Rdev => 4,
                    InodeXField.FinderInfo => 32,
                    InodeXField.FsUuid => 16,
                    InodeXField.Dstream => 40,
                    InodeXField.Name => NameLength(v, val, v.Length - val),
                    _ => -1,
                };
                if (expect < 0) return type == InodeXField.Name ? "name" : $"type {type}";
                if (!types.Add(type)) return $"duplicate {type}";
                if (size != expect) return $"size {type}";
                byte? fixedFlags = type switch
                {
                    InodeXField.Name => XfDoNotCopy,
                    InodeXField.Dstream => XfSystem,
                    InodeXField.SparseBytes => XfSystem | XfChildrenInherit,
                    InodeXField.DirStatsKey => XfSystem | XfDoNotCopy,
                    _ => null,
                };
                if (fixedFlags is { } ff && flags != ff) return $"flags {type}";
                if (type == InodeXField.Dstream && val + 24 <= v.Length) cryptoId = Bin.U64(v, val + 16);
                int pad = ((size + 7) & ~7) - size;
                len -= size + pad;
                if (len < 0) return "overflow";
                val += size + pad;
            }
            return len != 0 ? "length" : null;
        }

        /// <summary>Ad alanının NUL dahil boyu (apfsck read_name_xfield: kalan değer içinde NUL'a dek); NUL yoksa -1.</summary>
        private static int NameLength(byte[] v, int at, int max)
        {
            if (max <= 0 || at >= v.Length) return -1;
            int nul = v.AsSpan(at, Math.Min(max, v.Length - at)).IndexOf((byte)0);
            return nul < 0 ? -1 : nul + 1;
        }
    }
}
