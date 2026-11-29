namespace Titan.Application.Queries.Catalog.FunctionCluster.Contracts;

// Function clusters come from configuration (FunctionClusterOptions), like the Incus clusters: no aggregate behind them.
// The result type is the same ClusterInfo as GET /v1/clusters, so a client reads both lists alike.
public record ListFunctionClustersQuery();
