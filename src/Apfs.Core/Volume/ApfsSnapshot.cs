using Apfs.Container;
using Apfs.Util;

namespace Apfs.Volume;

/// <summary>
/// Birimin bir anlık görüntüsü (1.9.8; <c>j_snap_metadata_val_t</c>): o anki dosya sistemi, birimin canlı nesne haritasından
/// <see cref="Xid"/>'ten büyük olmayan nesnelerle okunur (<see cref="ApfsVolume.OpenSnapshot"/>).
/// </summary>
/// <param name="Xid">Anlık görüntünün işlem numarası (kaydın nesne kimliği).</param>
/// <param name="SuperblockPaddr">O anki birim süper bloğunun kopyası (fiziksel nesne).</param>
public sealed record ApfsSnapshot(ulong Xid, string Name, long CreateTimeNs, ulong SuperblockPaddr)
{
    /// <summary>Time Machine'in anlık görüntü adlarının başı (yedek diskinde <c>….backup</c>, Mac'in kendi diskinde <c>….local</c>).</summary>
    public const string TimeMachinePrefix = "com.apple.TimeMachine.";

    public bool IsTimeMachine => Name.StartsWith(TimeMachinePrefix, StringComparison.Ordinal);

    /// <summary>Verisi siliniyor (0x1) ya da birleştiriliyor (0x2): blokları geri verilmiş olabilir, dosya verisinde sağlama
    /// olmadığı için sessizce yanlış içerik okunurdu → listelenmez.</summary>
    private const uint UnreadableFlags = 0x1 | 0x2;

    /// <summary>Okunan en çok anlık görüntü (bozuk ağaç belleği doldurmasın; Time Machine diskinde yüzler mertebesinde).</summary>
    internal const int MaxCount = 10_000;

    /// <summary>
    /// <c>snap_meta</c> ağacının (fiziksel, şifresiz) kayıtları, eskiden yeniye. Ağaç okunamazsa liste boştur ve nedeni
    /// <paramref name="warnings"/>'e yazılır: birimin kendisi bundan etkilenmez.
    /// </summary>
    internal static IReadOnlyList<ApfsSnapshot> ReadAll(ObjectReader reader, ulong treePaddr, List<string> warnings)
    {
        if (treePaddr == 0) return [];
        var list = new List<ApfsSnapshot>();
        int unreadable = 0;
        try
        {
            var tree = new BTree.BTree(reader, treePaddr, ApfsConstants.TypeSnapMetaTree, resolveVirtual: null);
            // Üst veri kayıtları (tür 1) xid'e göre önce gelir; ad kayıtları (tür 11) en büyük nesne kimliğindedir
            foreach (var e in tree.Scan(k => JKey.ObjId(k) == JKey.ObjIdMask ? 1 : 0))
            {
                if (JKey.Type(e.Key) != JType.SnapMetadata) continue;
                if (e.Value.Length < 50) throw ApfsException.Corrupt(CoreText.T("Volume.SnapshotRecordShort"));
                if ((Bin.U32(e.Value, 44) & UnreadableFlags) != 0) { unreadable++; continue; }
                if (list.Count == MaxCount)
                {
                    warnings.Add(CoreText.T("Volume.TooManySnapshots", MaxCount));
                    break;
                }
                string name = Bin.Utf8NameZ(Bin.Slice(e.Value, 50, Bin.U16(e.Value, 48)));
                list.Add(new ApfsSnapshot(JKey.ObjId(e.Key), name, (long)Bin.U64(e.Value, 16), Bin.U64(e.Value, 8)));
            }
        }
        catch (ApfsException e)
        {
            warnings.Add(CoreText.T("Volume.SnapshotsUnreadable", e.Message));
            return [];
        }
        if (unreadable > 0) warnings.Add(CoreText.T("Volume.SnapshotsBeingDeleted", unreadable));
        return list;
    }
}
