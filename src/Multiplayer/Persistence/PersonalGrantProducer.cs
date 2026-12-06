using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>How one declaration ended at the append store.</summary>
    internal enum PersonalGrantAppendDisposition : byte
    {
        /// <summary>A new immutable event became a durable pending append.</summary>
        Appended = 1,

        /// <summary>The identical event was already recorded; nothing was written.</summary>
        AlreadyPresent = 2,

        /// <summary>The store refused it; nothing was recorded and the failure says why.</summary>
        Refused = 3
    }

    internal sealed class PersonalGrantAppendResult
    {
        internal PersonalGrantAppendResult(PersonalGrantDeclaration declaration,
            PersonalGrantAppendDisposition disposition,
            CampaignGrantAppendFailure failure, GrantEventRecord recorded,
            CampaignGrantTip tip)
        {
            Declaration = declaration;
            Disposition = disposition;
            Failure = failure;
            Recorded = recorded;
            Tip = tip;
        }

        internal PersonalGrantDeclaration Declaration { get; }
        internal PersonalGrantAppendDisposition Disposition { get; }
        internal CampaignGrantAppendFailure Failure { get; }

        /// <summary>The event as the store holds it; null when the append was refused.</summary>
        internal GrantEventRecord Recorded { get; }

        /// <summary>The successor obligations after this append; null when refused.</summary>
        internal CampaignGrantTip Tip { get; }
    }

    internal sealed class PersonalGrantAppendReport
    {
        private readonly PersonalGrantAppendResult[] results;

        internal PersonalGrantAppendReport(PersonalGrantAppendResult[] ownedResults)
        {
            results = ownedResults;
            for (int i = 0; i < results.Length; i++)
            {
                switch (results[i].Disposition)
                {
                    case PersonalGrantAppendDisposition.Appended: Appended++; break;
                    case PersonalGrantAppendDisposition.AlreadyPresent: AlreadyPresent++; break;
                    default: Refused++; break;
                }
                if (results[i].Tip != null) Tip = results[i].Tip;
            }
        }

        internal int Count => results.Length;
        internal PersonalGrantAppendResult Get(int index) => results[index];
        internal int Appended { get; }
        internal int AlreadyPresent { get; }
        internal int Refused { get; }

        /// <summary>True when every declaration is now recorded in the campaign.</summary>
        internal bool IsComplete => Refused == 0 && results.Length != 0;

        /// <summary>The newest successor obligations the store returned, if any append succeeded.</summary>
        internal CampaignGrantTip Tip { get; }
    }

    /// <summary>
    /// The host's producer seam: records the personal grants a quest or milestone
    /// success declares as immutable events of the campaign, through
    /// <see cref="CampaignGrantAppendStore"/> and under its publication lease, at
    /// the exact committed head the host reads when it appends.
    /// <para>
    /// Each declaration is one append. A retry of the same success is the same
    /// event (the store recognises it by its deterministic id), so the producer
    /// can be called again after any partial result, after a refusal or from a
    /// second success hook without ever recording an obligation twice. A head
    /// that moved between the read and the append (a checkpoint committed) is read
    /// again a bounded number of times. Nothing here applies a reward, publishes a
    /// checkpoint or touches a character: the events become part of the next
    /// checkpoint through the append tip, and a character receives them through
    /// <see cref="PersonalGrantCharacterTracker"/>. A refusal never throws; the
    /// caller keeps the legacy delivery path and tries again later.
    /// </para>
    /// <para>
    /// Unique story tokens are not personal grants and never pass through here.
    /// </para>
    /// </summary>
    internal static class PersonalGrantProducer
    {
        /// <summary>How many times a moved head is read again for one declaration.</summary>
        internal const int MaximumHeadRereads = 2;

        /// <summary>
        /// Records every declaration at the live head. Returns true only when all
        /// of them are recorded (appended now or already present); the report is
        /// produced for any well-formed call, including a partial or refused one.
        /// </summary>
        internal static bool TryAppend(string storeRoot,
            Func<CampaignRevisionReference> readLiveHead,
            IReadOnlyList<PersonalGrantDeclaration> declarations,
            out PersonalGrantAppendReport report)
            => TryAppend(storeRoot, readLiveHead, declarations,
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores, out report);

        internal static bool TryAppend(string storeRoot,
            Func<CampaignRevisionReference> readLiveHead,
            IReadOnlyList<PersonalGrantDeclaration> declarations,
            ICheckpointPublicationFiles files, out PersonalGrantAppendReport report)
        {
            report = null;
            if (string.IsNullOrEmpty(storeRoot) || readLiveHead == null ||
                declarations == null || declarations.Count == 0 || files == null)
                return false;
            for (int i = 0; i < declarations.Count; i++)
                if (declarations[i] == null) return false;

            var results = new PersonalGrantAppendResult[declarations.Count];
            for (int i = 0; i < declarations.Count; i++)
                results[i] = AppendOne(storeRoot, readLiveHead, declarations[i], files);
            report = new PersonalGrantAppendReport(results);
            return report.IsComplete;
        }

        private static PersonalGrantAppendResult AppendOne(string storeRoot,
            Func<CampaignRevisionReference> readLiveHead,
            PersonalGrantDeclaration declaration, ICheckpointPublicationFiles files)
        {
            CampaignGrantAppendFailure failure = CampaignGrantAppendFailure.HeadMissing;
            for (int attempt = 0; attempt <= MaximumHeadRereads; attempt++)
            {
                CampaignRevisionReference head;
                try { head = readLiveHead(); }
                catch (Exception) { head = null; }
                if (head == null)
                {
                    failure = CampaignGrantAppendFailure.HeadMissing;
                    break;
                }

                try
                {
                    if (CampaignGrantAppendStore.TryAppend(storeRoot, head,
                            declaration.ProducerKey, declaration.ReceiptId,
                            declaration.ItemId, declaration.Count, files,
                            out CampaignGrantAppendResult appended, out failure))
                        return new PersonalGrantAppendResult(declaration,
                            appended.AlreadyPresent
                                ? PersonalGrantAppendDisposition.AlreadyPresent
                                : PersonalGrantAppendDisposition.Appended,
                            CampaignGrantAppendFailure.None, appended.Appended,
                            appended.Tip);
                }
                catch (Exception)
                {
                    failure = CampaignGrantAppendFailure.StorageFailure;
                    break;
                }

                // Only a head that moved is worth reading again: any other refusal
                // (a busy lease, a full chain, a corrupt one) would repeat.
                if (failure != CampaignGrantAppendFailure.HeadChanged) break;
            }
            return new PersonalGrantAppendResult(declaration,
                PersonalGrantAppendDisposition.Refused, failure, null, null);
        }
    }
}
