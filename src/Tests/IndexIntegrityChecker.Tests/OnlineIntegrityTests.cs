using Lucene.Net.Analysis;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SenseNet.Search;
using SenseNet.Search.Indexing;
using SenseNet.Search.Lucene29;

namespace IndexIntegrityChecker.Tests;

[TestClass]
public class OnlineIntegrityTests
{
    [TestMethod]
    public void LiveCheckPinsCommitAndRepairSurvivesAnUnrelatedCommit()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"integrity-lucene-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var manager = new LuceneSearchManager(new IndexDirectory("0", directory));
        manager.SetIndexingInfo(new Dictionary<string, Analyzer>(), new Dictionary<string, IndexValueType>
        {
            [IndexFieldName.VersionId] = IndexValueType.Int
        });
        manager.Start(TextWriter.Null);
        try
        {
            manager.WriteIndex(null, null, new[] { Document(42) });
            manager.WriteActivityStatusToIndex(new IndexingActivityStatus { LastActivityId = 10 });
            using (var check = manager.OpenIntegrityReader(CancellationToken.None))
            {
                manager.WriteIndex(null, null, new[] { Document(43) });
                manager.WriteActivityStatusToIndex(new IndexingActivityStatus { LastActivityId = 12, Gaps = [11] });
                var rows = new List<SavedIndexVersion>();
                var pathsFromIssues = new List<string?>();
                check.Export(directory, rows.Add, issue => pathsFromIssues.Add(issue.Path), CancellationToken.None);
                Assert.IsTrue(pathsFromIssues.Count > 0);
                Assert.IsTrue(pathsFromIssues.All(path => path == "/Root/42"));
                Assert.AreEqual("/Root/42", rows.Single().Path);
                CollectionAssert.AreEqual(new[] { 42 }, rows.Select(row => row.VersionId).ToArray());
                Assert.AreEqual(10, check.Activity.LastActivityId);
            }

            var probe = manager.ProbeIntegrity(new[] { 42, 43 }, directory, CancellationToken.None);
            CollectionAssert.AreEqual(new[] { 42, 43 }, probe.Documents.Select(row => row.VersionId).ToArray());
            manager.WriteActivityStatusToIndex(new IndexingActivityStatus { LastActivityId = 14, Gaps = [11, 13] });
            Assert.IsTrue(manager.TryApplyIntegrityRepairs(probe.Revision,
                new IndexIntegrityUpdate[] { new(42, null), new(43, Document(43)) }, CancellationToken.None));

            var rerun = manager.ProbeIntegrity(new[] { 42, 43 }, directory, CancellationToken.None);
            CollectionAssert.AreEqual(new[] { 43 }, rerun.Documents.Select(row => row.VersionId).ToArray());
            var status = manager.ReadActivityStatusFromIndex();
            Assert.AreEqual(14, status.LastActivityId);
            CollectionAssert.AreEqual(new[] { 11, 13 }, status.Gaps);

            manager.WriteIndex(null, null, new[] { Document(44) });
            Assert.IsFalse(manager.TryApplyIntegrityRepairs(rerun.Revision,
                new IndexIntegrityUpdate[] { new(43, null) }, CancellationToken.None));
        }
        finally
        {
            manager.ShutDown();
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public void LiveCheckChecksCapacityWhileWritingRawIssues()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"integrity-lucene-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var manager = new LuceneSearchManager(new IndexDirectory("0", directory));
        manager.SetIndexingInfo(new Dictionary<string, Analyzer>(), new Dictionary<string, IndexValueType>
        {
            [IndexFieldName.VersionId] = IndexValueType.Int
        });
        manager.Start(TextWriter.Null);
        try
        {
            manager.WriteIndex(null, null, Enumerable.Range(1, 1000).Select(Document).ToArray());
            manager.WriteActivityStatusToIndex(new IndexingActivityStatus { LastActivityId = 10 });
            using var check = manager.OpenIntegrityReader(CancellationToken.None);
            var issuePath = Path.Combine(directory, "raw-issues.jsonl");
            var error = Assert.ThrowsException<IOException>(() => check.Export(directory,
                _ => Assert.Fail("Version rows must not be written before the raw issue capacity check."),
                _ => Assert.Fail("Raw issues must not be replayed after the storage limit is reached."),
                () =>
                {
                    Assert.IsTrue(new FileInfo(issuePath).Length > 0);
                    throw new IOException("Storage limit reached.");
                }, CancellationToken.None));

            Assert.AreEqual("Storage limit reached.", error.Message);
            Assert.AreEqual(4096, File.ReadLines(issuePath).Count());
        }
        finally
        {
            manager.ShutDown();
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public void RepairByVersionIdCommitsWithoutAProbe()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"integrity-lucene-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var manager = new LuceneSearchManager(new IndexDirectory("0", directory));
        manager.SetIndexingInfo(new Dictionary<string, Analyzer>(), new Dictionary<string, IndexValueType>
        {
            [IndexFieldName.VersionId] = IndexValueType.Int
        });
        manager.Start(TextWriter.Null);
        try
        {
            manager.WriteIndex(null, null, [Document(41), Document(42)]);
            manager.WriteActivityStatusToIndex(new IndexingActivityStatus { LastActivityId = 10, Gaps = [9] });

            manager.ApplyIntegrityRepairs([new(41, null), new(42, Document(42)), new(43, Document(43))],
                CancellationToken.None);

            using var check = manager.OpenIntegrityReader(CancellationToken.None);
            var ids = new List<int>();
            check.Export(directory, row => ids.Add(row.VersionId), _ => { }, CancellationToken.None);
            CollectionAssert.AreEqual(new[] { 42, 43 }, ids);
            Assert.AreEqual(10, check.Activity.LastActivityId);
            CollectionAssert.AreEqual(new[] { 9 }, check.Activity.Gaps);
        }
        finally
        {
            manager.ShutDown();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static IndexDocument Document(int id)
    {
        var document = new IndexDocument();
        document.Add(new IndexField(IndexFieldName.VersionId, id, IndexingMode.AnalyzedNoNorms,
            IndexStoringMode.Yes, IndexTermVector.No));
        document.Add(new IndexField(IndexFieldName.Path, $"/Root/{id}", IndexingMode.NotAnalyzed,
            IndexStoringMode.Yes, IndexTermVector.No));
        return document;
    }
}
