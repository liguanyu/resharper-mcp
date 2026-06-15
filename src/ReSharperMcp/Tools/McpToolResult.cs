namespace ReSharperMcp.Tools
{
    internal interface IMcpTextResult
    {
        string Text { get; }
    }

    internal interface IMcpCommitDocumentsResult
    {
        bool CommitDocuments { get; }
    }
}
