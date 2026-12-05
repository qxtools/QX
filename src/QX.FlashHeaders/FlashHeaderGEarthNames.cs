namespace Qx.FlashHeaders;

public sealed partial class FlashHeaderNameResolver
{
    static readonly (FlashMessageDirection Direction, string Client, string GEarth)[] GEarthNames =
    [
        (FlashMessageDirection.Incoming, "EmailStatus", "EmailStatusResult"),
        (FlashMessageDirection.Incoming, "MySanctionStatus", "SanctionStatus"),
        (FlashMessageDirection.Incoming, "WiredLinkConfigurationInvalidated", "WiredLinkInvalidated"),
        (FlashMessageDirection.Incoming, "NftMarketplaceBuyOfferResult", "NftMarketplaceBuyResult"),
        (FlashMessageDirection.Incoming, "Room", "RoomEvent"),
        (FlashMessageDirection.Incoming, "ModerationCaution", "ModeratorCaution"),
        (FlashMessageDirection.Outgoing, "RecolorFurniture", "FurniRecolor"),
        (FlashMessageDirection.Outgoing, "Cancel", "CancelEvent"),
        (FlashMessageDirection.Outgoing, "Edit", "EditEvent"),
        (FlashMessageDirection.Outgoing, "WiredLinkGetConfiguration", "WiredLinkOpen"),
        (FlashMessageDirection.Outgoing, "VariableLeaderboardReplaceSubscription", "VariableLeaderboardSubscribe"),
        (FlashMessageDirection.Outgoing, "NftMarketplaceBuyOffer", "BuyNftMarketplaceOffer"),
        (FlashMessageDirection.Outgoing, "NftMarketplaceGetItemStats", "GetNftMarketplaceItemStats"),
        (FlashMessageDirection.Outgoing, "NftMarketplaceMakeOffer", "MakeNftMarketplaceOffer"),
        (FlashMessageDirection.Outgoing, "SetFurnitureLabelData", "SetFurnitureLabel"),
        (FlashMessageDirection.Outgoing, "SynchronizeSharedAddons", "SynchronizeVariableAddon")
    ];

    static void ApplyGEarthNames(FlashHeaderMap map)
    {
        FlashHeaderDefinition[] definitions = [.. map.Incoming.Concat(map.Outgoing)];
        var taken = new HashSet<(FlashMessageDirection, string)>(
            definitions
                .Where(definition => !string.IsNullOrEmpty(definition.Name))
                .Select(definition => (definition.Direction, definition.Name!)));
        foreach (FlashHeaderDefinition definition in definitions)
        {
            if (definition.Name is not { } client_name)
                continue;
            foreach ((FlashMessageDirection direction, string client, string gearth) in GEarthNames)
            {
                if (direction != definition.Direction ||
                    client != client_name ||
                    !taken.Add((direction, gearth)))
                {
                    continue;
                }
                definition.SemanticAliases = [.. definition.SemanticAliases, client_name];
                definition.Name = gearth;
                break;
            }
        }
    }
}
