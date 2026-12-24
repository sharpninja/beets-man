        custom "FollowOnDesktopListenerEntities" "Follow On Desktop Listener Entities" {
            include desktopPlaylist desktopListening desktopSharedPreference desktopDraft desktopPlayback desktopOverride desktopShortcuts desktopPluginRegistry desktopOperation desktopBatchMode desktopBatchEntry desktopBatchReceipt desktopBatchImportCopy desktopCheckpoint desktopSchema desktopNativeBinding desktopNativeKey desktopRating desktopProfile desktopPlaybackPolicy desktopTrackOptions desktopAlbumOptions desktopAlbumSourceCheck desktopRecordingRelation desktopMediaJob desktopNativeManagementReview desktopNativeOutbox
            autoLayout lr
        }
        custom "FollowOnDesktopReplicaEntities" "Follow On Desktop Replica Entities" {
            include desktopBatchReceipt desktopCheckpoint directIdentity directProposal directAgreement directAdmission directChange directReceipt directCheckpoint directSnapshot directSnapshotRow directAudioRoot directTransfer directFile desktopNativeBinding desktopNativeKey desktopNativeAgreement desktopApply desktopNativeOutbox desktopNativeConflict desktopOperation desktopRegisteredAudioAdmission desktopRegisteredAudioTransfer desktopRegisteredAudioFile
            autoLayout lr
        }
        custom "FollowOnHostRecordEntities" "Follow On Host Record Entities" {
            include hostPlaylist hostListening hostPreference hostInstance hostDesktopRegistryHead hostBeetsSetup hostJob hostMaintenancePlan hostBatchPublication hostBatchEntry hostBatchImportPart hostImportUpload hostReceipt hostRevision hostChange hostDelivery hostPcMirrorState hostSchema hostNativeKey hostNativeAgreement hostNativeApply hostNativeConflict hostRating
            autoLayout lr
        }
        custom "FollowOnHostMediaEntities" "Follow On Host Media Entities" {
            include hostPlaylist hostInstance hostReceipt hostRevision hostExport hostExportEntry hostExportManifest hostExportOwnedFile hostExportJournal hostExportJournalItem hostExportScan hostExportScanItem hostPcMirrorState hostNativeKey hostNativeAgreement hostRegisteredAudioSource
            autoLayout lr
        }
