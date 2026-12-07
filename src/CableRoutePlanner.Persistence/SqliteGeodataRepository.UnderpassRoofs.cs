using CableRoutePlanner.Application;
using CableRoutePlanner.Domain;
using Microsoft.Data.Sqlite;

namespace CableRoutePlanner.Persistence;

public sealed partial class SqliteGeodataRepository
{
    private sealed record UnderpassRoofData(Dictionary<long, List<long>> EntranceNodes,
        Dictionary<long, List<long>> ElevatedNetworks);

    private UnderpassRoofData ReadUnderpassRoofs(SqliteConnection connection)
    {
        Dictionary<long, List<long>> entrances = [];
        Dictionary<long, List<long>> networks = [];
        using SqliteCommand command = connection.CreateCommand();
        if (_tables.Value.Contains("underpass_roof_entrances"))
        {
            command.CommandText = "SELECT roof_id,node_id FROM underpass_roof_entrances ORDER BY roof_id,node_id";
            entrances = ReadRoofLinks(command);
        }

        if (_tables.Value.Contains("underpass_elevated_roof_networks"))
        {
            command.CommandText = "SELECT roof_id,network_id FROM underpass_elevated_roof_networks ORDER BY roof_id,network_id";
            networks = ReadRoofLinks(command);
        }

        return new(entrances, networks);
    }

    private static Dictionary<long, List<long>> ReadRoofLinks(SqliteCommand command)
    {
        Dictionary<long, List<long>> roofs = [];
        using SqliteDataReader reader = command.ExecuteReader();
        while (reader.Read())
        {
            long roofId = reader.GetInt64(0);
            if (!roofs.TryGetValue(roofId, out List<long>? entrances))
            {
                entrances = [];
                roofs.Add(roofId, entrances);
            }

            entrances.Add(reader.GetInt64(1));
        }

        return roofs;
    }

    private static MapFeature AttachUnderpassRoof(MapFeature feature, UnderpassRoofData roofs)
    {
        if (feature.Kind != TerrainKind.Building)
        {
            return feature;
        }

        List<long>? entrances = roofs.EntranceNodes.GetValueOrDefault(feature.Id);
        List<long>? networks = roofs.ElevatedNetworks.GetValueOrDefault(feature.Id);
        return entrances is null && networks is null ? feature : feature with
        {
            UnderpassRoofEntranceNodeIds = entrances?.AsReadOnly(),
            UnderpassElevatedRoofNetworkIds = networks?.AsReadOnly()
        };
    }
}
