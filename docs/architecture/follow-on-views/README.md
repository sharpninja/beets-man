# Follow-on C4 views

These views render the [follow-on Structurizr model](../follow-on.dsl) and its two includes. The validation receipt pins the model sources and the collection inventory by SHA-256. It also records validation of the [Phase 0 model](../workspace.dsl) and its includes.

- [System context](FollowOnContext.svg)
- [Containers](FollowOnContainers.svg)
- [Desktop components](FollowOnDesktopComponents.svg)
- [Registered host components](RegisteredHostComponents.svg)
- [Continuous music grid](ContinuousMusicGrid.svg)
- [Apply a native replica change](NativeReplicaApply.svg)
- [Publish a registered-host change](RegisteredReplicaPublish.svg)
- [Select a shared metadata provider](SharedMetadataSelection.svg)
- [Recover video visualization after plugin exit or disablement](VideoExtensionRecovery.svg)
- [Publish a mixed library batch](MixedLibraryBatchPublication.svg)
- [Desktop listener and playback collections](FollowOnDesktopListenerEntities.svg)
- [Desktop replica collections](FollowOnDesktopReplicaEntities.svg)
- [Host record and native-operation collections](FollowOnHostRecordEntities.svg)
- [Host export and media collections](FollowOnHostMediaEntities.svg)

The [validation receipt](validation.json) records the pinned Structurizr image, executable and input digests, commands, exit statuses, and log paths. PlantUML rendered all 14 diagrams with Smetana. The revised desktop listener, desktop replica, Host record, and Host media views show the playback checkpoint discriminator and the actual native and retained relationships. The other ten PlantUML sources matched the previous render inputs, and their published SVGs retain their verified digests. The [plan and binding ledger](../../plans/PLAN-BEETSMAN-001.migration.md#scope-and-bindings) maps the affected requirements and task groups to C4 element IDs.
