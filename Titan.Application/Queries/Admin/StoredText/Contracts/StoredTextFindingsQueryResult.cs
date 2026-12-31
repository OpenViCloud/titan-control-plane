using Titan.Application.Abstractions;

namespace Titan.Application.Queries.Admin.StoredText.Contracts;

/// The counts are of every finding; Findings stops at the handler's ceiling.
public record StoredTextFindingsQueryResult(int OpenCount, int AcceptedCount, List<StoredTextFindingRow> Findings);
