using Qx.Protocol;

namespace Qx.Model;

internal static class Html5Wire
{
    public static bool Applies(in PacketReader reader) =>
        reader.Context?.WireProfile.Client is WireClient.Html5;

    public static bool Applies(in PacketWriter writer) =>
        writer.Context?.WireProfile.Client is WireClient.Html5;
}
