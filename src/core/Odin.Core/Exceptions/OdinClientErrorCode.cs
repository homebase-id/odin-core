namespace Odin.Core.Exceptions;

public enum OdinClientErrorCode
{
    NoErrorCode = 0,
    UnhandledScenario = 1,
    ArgumentError = 2,

    // general input errors
    InvalidEmail = 10,
    
    // Auth Errors 10xx
    InvalidAuthToken = 1001,
    SharedSecretEncryptionIsInvalid = 1002,
    PublicKeyEncryptionIsInvalid = 1004,
    PasswordRecoveryNotConfigured = 1005,

    /// <summary>
    /// The caller lacks a permission key the call needs (HTTP 403): an app or guest its grant doesn't give, a peer its
    /// circles don't.  The problem details name the keys that would do as <c>permissionKeys</c>, any one of them (the
    /// values of PermissionKeys).
    /// </summary>
    MissingPermissionKey = 1006,

    // Notifcation Errors 20xx
    InvalidNotificationType = 2001,
    UnknownNotificationId = 2002,
    TooManyScheduledNotifications = 2003,


    // Circle Errors 30xx
    AtLeastOneDriveOrPermissionRequiredForCircle = 3001,
    CannotAllowCirclesOnAuthenticatedOnly = 3002,
    CannotAllowCirclesOrIdentitiesOnAnonymousOrOwnerOnly = 3003,
    CannotDeleteCircleWithMembers = 3004,
    IdentityAlreadyMemberOfCircle = 3005,
    NotAConnectedIdentity = 3006,
    NotAFollowerIdentity = 3007,
    IdentityNotFollowed = 3008,
    IdentityAlreadyFollowed = 3009,
    CannotGrantAutoConnectedMoreCircles = 3010, // retired with the system circles (#1809); not reused
    IncomingRequestNotFound = 3011,
    CannotClearReviewWhilePersonalCircleMember = 3012,
    CannotGrantKeysOnAmbientCircle = 3013,
    CannotGrantReadOnAmbientCircle = 3014,
    CircleAlreadyHasOwningApp = 3015,
    CircleNotFound = 3016,
    CannotReassignSystemCircle = 3017, // retired with the system circles (#1809); not reused
    CannotDisableSystemCircle = 3018, // retired with the system circles (#1809); not reused
    CannotDeleteSystemCircle = 3019, // retired with the system circles (#1809); not reused
    CannotDeleteBuiltInCircle = 3020,
    CircleSlugTaken = 3021,
    ContactNotReviewed = 3022,
    CircleShareKeyAlreadySet = 3023,
    CircleShareKeyNotSet = 3024,
    NotACircleMember = 3025,
    InvalidShareKey = 3026,
    CircleShareKeyChanged = 3027,
    NotReviewedByOwner = 3028, // the identity asked hasn't reviewed the caller's connection yet (a circle key copy, a shard)

    // Drive mgmt errors 40xx
    CannotAllowAnonymousReadsOnOwnerOnlyDrive = 4001,
    CannotUpdateNonActiveFile = 4002,
    DriveAliasAndTypeAlreadyExists = 4003,
    InvalidGrantNonExistingDrive = 4004,
    CannotAllowSubscriptionsOnOwnerOnlyDrive = 4004,
    DriveAlreadyHasOwningApp = 4005,
    CannotSetOwningAppOnSystemDrive = 4006,
    /// <summary>
    /// No longer thrown as of v19.  Its only source was drive adoption refusing to rename a slug the
    /// drive already carried; adoption now takes the caller's slug, because the app half of the address
    /// changes with the owner anyway.  Kept so the numbering stays a stable wire contract.
    /// </summary>
    DriveSlugAlreadySet = 4007,

    /// <summary>
    /// A drive with this alias was deleted -- an app uninstall does this -- and its background purge has not finished,
    /// so the alias cannot be used again yet. The drive purge status says where it is.
    /// </summary>
    DriveStillBeingDeleted = 4008,

    /// <summary>A drive nobody but the owner may list can't let followers subscribe: the feed would push them every file.</summary>
    CannotAllowSubscriptionsOnDriveThatBlocksEnumeration = 4009,

    /// <summary>
    /// The app that owns this built-in drive or circle was uninstalled (#2138): installing the app again comes first,
    /// since nothing could delete one left without its app.
    /// </summary>
    OwningAppUninstalled = 4010,

    // Drive errors 41xx
    CannotOverwriteNonExistentFile = 4101,
    CannotUploadEncryptedFileForAnonymous = 4102,
    DriveSecurityAndAclMismatch = 4104,
    ExistingFileWithUniqueId = 4105,
    FileNotFound = 4106,
    IdAlreadyExists = 4107,
    InvalidInstructionSet = 4108,
    InvalidKeyHeader = 4109,
    InvalidRecipient = 4110,
    InvalidTargetDrive = 4111,
    InvalidThumnbnailName = 4112,
    InvalidTransferFileType = 4113,
    InvalidTransferType = 4114,
    MalformedMetadata = 4115,
    MissingUploadData = 4116,
    TransferTypeNotSpecified = 4117,
    UnknownId = 4118,
    InvalidPayload = 4119,
    CannotUseReservedFileType = 4120,
    InvalidReferenceFile = 4122,
    CannotUseReferencedFileOnStandardFiles = 4123,
    CannotUseGroupIdInTextReactions = 4124,
    InvalidFileSystemType = 4125,
    InvalidDrive = 4126,
    InvalidChunkStart = 4128,
    MissingVersionTag = 4159,
    VersionTagMismatch = 4160,
    InvalidFile = 4161,
    InvalidQuery = 4162,
    InvalidUpload = 4163,
    InvalidPayloadNameOrKey = 4164,
    FileLockedDuringWriteOperation = 4165,
    InvalidGlobalTransitId = 4166,
    MaxContentLengthExceeded = 4167,
    InvalidPayloadContent = 4168,
    CannotModifyRemotePayloadIdentity = 4169,
    MissingPayloadKeys = 4170,
    ThumbnailTooLarge = 4171,
    MustRotateKeyHeaderIvWhenUpdating = 4172,
    CannotSourceDriveStorageKeyForGrant = 4173,
    PayloadVersionGone = 4174,
    PayloadHashMismatch = 4175,
    InvalidPayloadHash = 4176,
    PayloadHashRequired = 4177,
    PayloadHashMissing = 4178,
    PayloadGone = 4179,
    ExistingFileWithGlobalTransitId = 4180,

    /// <summary>A payload or thumbnail of a deleted file was asked for (HTTP 404): the file was there and is deleted</summary>
    FileDeleted = 4181,


    // Connection errors 50xx
    NotAnAutoConnection = 5001, // retired with the system circles (#1809); not reused
    IdentityMustBeConnected = 5002,
    ConnectionRequestToYourself = 5003,
    BlockedConnection = 5004,
    IdentityIsNotBlocked = 5010,
    CannotSendConnectionRequestToValidConnection = 5005,
    RemoteServerMissingOutgoingRequest = 5006,
    ConnectionRequestAlreadySent = 5007,
    RecipientIdentityNotConfigured = 5008,
    RecipientRequiresUpgrade = 5009,
    SenderRequiresUpgrade = 5011, // the caller's own identity must upgrade before it may connect (#2105)

    // App or YouAuth Domain Errors 60xx
    AppNotRegistered = 6001,
    AppRevoked = 6002,
    AppAlreadyRegistered = 6003,
    DomainNotRegistered = 6050,
    AppHasNoAuthorizedCircles = 6700,
    InvalidAccessRegistrationId = 6800,
    InvalidCorsHostName = 6850,

    //Transit errors
    RemoteServerReturnedForbidden = 7403,
    RemoteServerReturnedNotFound = 7404,
    RemoteServerReturnedInternalServerError = 7500,
    RemoteServerReturnedUnavailable = 7503,
    RemoteServerTransitRejected = 7900,
    InvalidTransitOptions = 7901,
    FileDoesNotHaveSender = 7902,
    MissingGlobalTransitId = 7903,
    RemoteServerIsNotAnOdinServer = 7904,
    RemoteServerOfflineOrUnavailable = 7905,


    RegistrationStatusNotReadyForFinalization = 8001,

    // System Errors 90xx
    InvalidFlagName = 9001,
    NotInitialized = 9002,
    UnknownFlagName = 9003,
    InvalidOrExpiredRsaKey = 9004,
    MissingVerificationHash = 9005,
    PasswordAlreadySet = 9006,
    IntroductoryRequestAlreadySent = 9007,

    // Zero-knowledge keys (docs/zero-knowledge-keys-plan.md)
    ZeroKnowledgeKeysAlreadySet = 9008,
    ZeroKnowledgeKeysNotSet = 9009,
    ZeroKnowledgeKeysRequired = 9010,
    DriveHasEncryptedFiles = 9011,
    DriveIsZeroKnowledge = 9012,

    // Recovery in the browser (docs/zero-knowledge-recovery-plan.md)
    PasswordLoginRequired = 9013,
    RecoveryPhraseTakenOver = 9014,
    RecoveryPhraseNotTakenOver = 9015,
    RecoveryPhraseMismatch = 9016,
    RecoveryPhraseNeedsReentry = 9017,

    // Deposits on zero-knowledge drives, and recovery with friends (docs/zero-knowledge-recovery-plan.md)
    DepositNeedsZeroKnowledgeDrive = 9018,
    /// <summary>
    /// A sealed key header replaces a sealed one, or its sender's converted one while no one else has changed the file
    /// (ZkDriveFiles.AssertMayReplace); the name predates that rule.
    /// </summary>
    DepositCannotBeUpdated = 9019,
    ShardHolderNotZeroKnowledge = 9020,
    AutomaticShardsReachThreshold = 9021,
    RecoveryNotReady = 9022,
    RecoveryUnderWayElsewhere = 9023,

    // The automated deal, and every automatic holder's own email (docs/zero-knowledge-recovery-plan.md)
    ShardLinkNoLongerValid = 9024,
    ShardHolderUnreachable = 9025,
    RecoveryBusy = 9026,

    // A zero-knowledge drive's own key headers (docs/zero-knowledge-drive-api-plan.md)
    ZkDriveKeyHeaderNeedsZeroKnowledgeDrive = 9027,
    ZkDriveFileCannotBeSent = 9028,

    // Zero-knowledge keys for apps, and converting a drive that keeps its key (docs/zero-knowledge-drive-api-plan.md, step 3)
    ZkAppKeyAlreadySet = 9029,
    ZkAppKeyMissing = 9030,
    ZkDriveNotGrantedToApp = 9031,
    DriveCannotBeConverted = 9032,

    // A deposit sealed to a key other than the drive's write-only key (docs/drive-public-keys-plan.md)
    SealedToUnknownKey = 9033,

    // A key holder's transform of a deposit into the drive's own key header (docs/zero-knowledge-drives.md)
    NotSealed = 9034,

    // Creating something at sign-up without a pass that is good for the name (docs/signup-guard.md)
    SignupPassNotValid = 9035,
}