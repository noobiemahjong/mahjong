using System.Reflection;
using Mahjong.Core.Protocol;
using Mahjong.Session;
using Mahjong.Session.Stream;
using Xunit;

namespace Mahjong.Tests.Session.Stream;

/// <summary>
/// 流层公共面：<c>Mahjong.Session.Stream</c> 的公开类型精确清单、枚举数值、两域映射、协议常量形态，
/// 以及 <c>Mahjong.Core.Stream</c> 零命中。数值与类型集合是已发布常量，逐项比对，不做「都非空」式弱断言。
/// </summary>
public sealed class StreamSurfaceTests
{
    [Fact]
    public void StreamNamespace_ExposesExactlyExpectedPublicTypes()
    {
        string[] actual = [.. typeof(ISessionStream).Assembly
            .GetExportedTypes()
            .Where(type => type.Namespace == "Mahjong.Session.Stream")
            .Select(type => type.Name)
            .OrderBy(name => name, StringComparer.Ordinal)];

        // C3：公开面精确清单，逐名比对；含子帧与批解码（SubFrameProfile/SubFrameError/
        // StreamSubFrameReader/BatchFrame/BatchFrameReader）。新增公开类型必须同批改本清单。
        Assert.Equal(
            new[]
            {
                "BatchFrame",
                "BatchFrameReader",
                "ISessionRecorder",
                "ISessionStream",
                "ISessionStreamFactory",
                "StreamEventKind",
                "StreamFrame",
                "StreamSubFrameReader",
                "StreamVisibility",
                "SubFrameError",
                "SubFrameProfile",
                "VisibilityPolicy",
            },
            actual);
        Assert.All(
            typeof(ISessionStream).Assembly.GetExportedTypes().Where(type => type.Namespace == "Mahjong.Session.Stream"),
            type => Assert.True(type.IsPublic || type.IsNestedPublic, $"{type.Name} 不是公开类型。"));
    }

    [Fact]
    public void StreamEventKind_HasFifteenEventsPlusBatch()
    {
        StreamEventKind[] values = Enum.GetValues<StreamEventKind>();

        // C1：16 成员 = Batch + 15 事件；数值逐项比对。
        Assert.Equal(16, values.Length);
        Assert.Equal(
            new byte[]
            {
                0x01,
                0x03, 0x04,
                0x10, 0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17, 0x18, 0x19, 0x1A, 0x1B, 0x1C,
            },
            values.Select(value => (byte)value).ToArray());
        Assert.Equal(15, values.Count(value => value != StreamEventKind.Batch));

        // C1：本地专有恰 2 个，占 0x01–0x0F 区（Batch 除外）。
        StreamEventKind[] localOnly = [.. values.Where(value => (byte)value <= 0x0F && value != StreamEventKind.Batch)];
        Assert.Equal(2, localOnly.Length);
        Assert.Equal(new[] { StreamEventKind.Deal, StreamEventKind.HandSync }, localOnly);
        Assert.Equal((byte)0x03, (byte)StreamEventKind.Deal);
        Assert.Equal((byte)0x04, (byte)StreamEventKind.HandSync);
        Assert.Equal((byte)0x1A, (byte)StreamEventKind.HorseRevealed);
        Assert.Equal((byte)0x1B, (byte)StreamEventKind.Reveal);
        Assert.Equal((byte)0x1C, (byte)StreamEventKind.HandCount);
    }

    [Fact]
    public void StreamVisibility_HasThreeViewsWithFixedValues()
    {
        // C2/C3：三个视角的数值是协议常量。
        Assert.Equal(3, Enum.GetValues<StreamVisibility>().Length);
        Assert.Equal((byte)0, (byte)StreamVisibility.Seat);
        Assert.Equal((byte)1, (byte)StreamVisibility.Spectator);
        Assert.Equal((byte)2, (byte)StreamVisibility.Panorama);
    }

    [Fact]
    public void StreamFrame_IsValueTypeWithFourPositionalMembers()
    {
        var frame = new StreamFrame(3, 7, StreamEventKind.Discarded, new byte[] { 0x02, 0x04, 0x00, 0x15, 0x00 });

        Assert.True(typeof(StreamFrame).IsValueType);
        string[] propertyNames =
        [
            .. typeof(StreamFrame).GetProperties()
                .Select(property => property.Name)
                .OrderBy(name => name, StringComparer.Ordinal),
        ];
        Assert.Equal(new[] { "Kind", "Payload", "Seq", "Tick" }, propertyNames);
        Assert.Equal(3L, frame.Seq);
        Assert.Equal(7L, frame.Tick);
        Assert.Equal(StreamEventKind.Discarded, frame.Kind);
        Assert.Equal(new byte[] { 0x02, 0x04, 0x00, 0x15, 0x00 }, frame.Payload.ToArray());
        Assert.Equal(frame, new StreamFrame(3, 7, StreamEventKind.Discarded, frame.Payload));
    }

    [Fact]
    public void KindMap_MapsFifteenEventsOneToOneAndRejectsBatch()
    {
        int mapped = 0;

        // C1/C4：15 个事件两域同名对应、数值不同（本地 1..15，流层 0x03/0x04/0x10..0x1C）；Batch 与未定义值都拒绝。
        foreach (StreamEventKind kind in Enum.GetValues<StreamEventKind>())
        {
            if (kind == StreamEventKind.Batch)
            {
                Assert.Throws<ArgumentOutOfRangeException>(() => StreamKindMap.ToSession(kind));
                continue;
            }

            // 两域同名不同值（本地 1..15，流层 0x03/0x04/0x10..0x1C），映射只能经 StreamKindMap 双向核对。
            SessionEventKind sessionKind = StreamKindMap.ToSession(kind);
            Assert.Equal(kind.ToString(), sessionKind.ToString());
            Assert.Equal(kind, StreamKindMap.ToStream(sessionKind));
            mapped++;
        }

        Assert.Equal(15, mapped);
        Assert.Throws<ArgumentOutOfRangeException>(() => StreamKindMap.ToSession((StreamEventKind)0x02));
        Assert.Throws<ArgumentOutOfRangeException>(() => StreamKindMap.ToSession((StreamEventKind)0xFF));
        Assert.Throws<ArgumentOutOfRangeException>(() => StreamKindMap.ToStream((SessionEventKind)0));
    }

    [Fact]
    public void ProtocolConstants_AreConstUShortsInCoreProtocolNamespace()
    {
        // C7：唯一落点是 Mahjong.Core.Protocol，且是 const ushort 字面量（编译期常量）。
        Assert.Equal("Mahjong.Core.Protocol", typeof(ProtocolVersion).Namespace);
        Assert.Equal("Mahjong.Core.Protocol", typeof(RulesVersion).Namespace);
        Assert.Equal("Mahjong.Core", typeof(ProtocolVersion).Assembly.GetName().Name);
        Assert.Equal((ushort)1, ProtocolVersion.Value);
        Assert.Equal((ushort)2, RulesVersion.Value);

        FieldInfo protocolValue = typeof(ProtocolVersion).GetField("Value")!;
        FieldInfo rulesValue = typeof(RulesVersion).GetField("Value")!;
        Assert.True(protocolValue.IsLiteral, "ProtocolVersion.Value 必须是 const。");
        Assert.True(rulesValue.IsLiteral, "RulesVersion.Value 必须是 const。");
        Assert.Equal(typeof(ushort), protocolValue.FieldType);
        Assert.Equal(typeof(ushort), rulesValue.FieldType);
    }

    [Fact]
    public void CoreAssemblies_HaveNoStreamNamespace()
    {
        Assembly[] assemblies = [typeof(ProtocolVersion).Assembly, typeof(ISessionStream).Assembly];

        // C3：Mahjong.Core.Stream 零命中（流层只落 Mahjong.Session）。
        foreach (Assembly assembly in assemblies)
        {
            Type[] offenders = [.. assembly
                .GetTypes()
                .Where(type => type.Namespace is not null
                    && (type.Namespace == "Mahjong.Core.Stream"
                        || type.Namespace.StartsWith("Mahjong.Core.Stream.", StringComparison.Ordinal)))];
            Assert.Empty(offenders);
        }

        // 有牙自检：同一扫描必须能命中真实存在的 Mahjong.Session.Stream。
        Assert.Contains(
            typeof(ISessionStream).Assembly.GetTypes(),
            type => type.Namespace == "Mahjong.Session.Stream");
    }
}