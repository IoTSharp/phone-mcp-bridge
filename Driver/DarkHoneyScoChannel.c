/* Experimental channel establishment using the existing MIT-licensed
 * DarkHoney device/ABI and documented Windows Bluetooth BRB interfaces.
 * No audio I/O. Control operations are serialized by the existing StateLock.
 */
#include "DarkHoneyScoInternal.h"

#ifdef DHSCO_EXPERIMENTAL_CHANNEL
#define SCO_BASIC_MASK (SCO_HV1 | SCO_HV2 | SCO_HV3)
#define SCO_EXT_MASK (SCO_EV3 | SCO_EV4 | SCO_EV5)
#define SCO_CVSD_VOICE (SCO_VS_IN_CODING_LINEAR | SCO_VS_IN_DATA_FORMAT_2C | \
    SCO_VS_IN_SAMPLE_SIZE_16BIT | SCO_VS_AIR_CODING_FORMAT_CVSD)

static BOOLEAN WasRemoved(PDHSCO_DEVICE_CONTEXT c)
{
    return InterlockedCompareExchange(&c->SurpriseRemoved, 0, 0) != 0;
}

static NTSTATUS RunBrb(PDHSCO_DEVICE_CONTEXT c, PBRB brb, ULONG size,
    DHSCO_CHANNEL_REPORT* report, BOOLEAN unregisterOnly)
{
    WDF_MEMORY_DESCRIPTOR memory;
    WDF_REQUEST_SEND_OPTIONS options;
    NTSTATUS sent, result;
    if (WasRemoved(c) && !unregisterOnly) { return STATUS_DEVICE_REMOVED; }
    WDF_MEMORY_DESCRIPTOR_INIT_BUFFER(&memory, brb, size);
    WDF_REQUEST_SEND_OPTIONS_INIT(&options, WDF_REQUEST_SEND_OPTION_TIMEOUT);
    WDF_REQUEST_SEND_OPTIONS_SET_TIMEOUT(&options, WDF_REL_TIMEOUT_IN_SEC(10));
    sent = WdfIoTargetSendInternalIoctlOthersSynchronously(WdfDeviceGetIoTarget(c->Device),
        WDF_NO_HANDLE, IOCTL_INTERNAL_BTH_SUBMIT_BRB, &memory, NULL, NULL, &options, NULL);
    if (report != NULL) {
        report->SubmissionStatus = sent;
        report->BrbStatus = brb->BrbHeader.Status;
        report->BluetoothStatus = brb->BrbHeader.BtStatus;
    }
    result = NT_SUCCESS(sent) ? brb->BrbHeader.Status : sent;
    if (NT_SUCCESS(result) && brb->BrbHeader.BtStatus != BTH_ERROR_SUCCESS) {
        result = STATUS_DEVICE_PROTOCOL_ERROR;
    }
    return result;
}

static BOOLEAN Uncertain(NTSTATUS status)
{
    return status == STATUS_IO_TIMEOUT || status == STATUS_TIMEOUT ||
        status == STATUS_CANCELLED || status == STATUS_DEVICE_PROTOCOL_ERROR ||
        status == STATUS_DEVICE_REMOVED;
}

/* Callbacks may run at DISPATCH_LEVEL. The context is the referenced file
 * object, not the device's mutable binding. Publish one request atomically.
 */
static VOID OnServerEvent(PVOID opaque, SCO_INDICATION_CODE code, PSCO_INDICATION_PARAMETERS p)
{
    WDFFILEOBJECT file = (WDFFILEOBJECT)opaque;
    DHSCO_CHANNEL_FILE* f = DhscoGetChannelFile(file);
    if (code == ScoIndicationAddReference) { WdfObjectReference(file); return; }
    if (code == ScoIndicationReleaseReference) { WdfObjectDereference(file); return; }
    if (code != ScoIndicationRemoteConnect || p == NULL || p->BtAddress != f->Address ||
        !InterlockedCompareExchange(&f->Listening, 0, 0)) { return; }
    if (InterlockedCompareExchange(&f->Pending, -1, 0) != 0) { return; }
    f->LinkType = p->Parameters.Connect.Request.LinkType;
    f->IncomingHandle = p->ConnectionHandle;
    InterlockedExchange(&f->Pending, 1);
}

static VOID OnChannelEvent(PVOID opaque, SCO_INDICATION_CODE code, PSCO_INDICATION_PARAMETERS p)
{
    WDFFILEOBJECT file = (WDFFILEOBJECT)opaque;
    if (code == ScoIndicationAddReference) { WdfObjectReference(file); }
    else if (code == ScoIndicationReleaseReference) { WdfObjectDereference(file); }
    else if (code == ScoIndicationRemoteDisconnect) {
        InterlockedExchange(&DhscoGetChannelFile(file)->Disconnected, 1);
        if (p != NULL) { p->Parameters.Disconnect.CloseNow = TRUE; }
    }
}

/* Preserve the ownership reference and refuse new sessions after uncertain
 * cleanup. No unregister by remote address alone and no foreign handles.
 */
static NTSTATUS UnregisterServer(PDHSCO_DEVICE_CONTEXT c)
{
    WDFFILEOBJECT file = c->ServerOwner;
    struct _BRB_SCO_UNREGISTER_SERVER* req;
    NTSTATUS status;
    if (file == NULL) { return STATUS_SUCCESS; }
    InterlockedExchange(&DhscoGetChannelFile(file)->Listening, 0);
    if (!c->ProfileInterfaceAcquired || c->Server == NULL) {
        c->Quarantined = TRUE;
        return STATUS_DEVICE_NOT_READY;
    }
    req = (struct _BRB_SCO_UNREGISTER_SERVER*)c->ProfileInterface.BthAllocateBrb(
        BRB_SCO_UNREGISTER_SERVER, DHSCO_POOL_TAG);
    if (req == NULL) { c->Quarantined = TRUE; return STATUS_INSUFFICIENT_RESOURCES; }
    req->BtAddress = DhscoGetChannelFile(file)->Address;
    req->ServerHandle = c->Server;
    status = RunBrb(c, (PBRB)req, (ULONG)sizeof(*req), NULL, TRUE);
    c->ProfileInterface.BthFreeBrb((PBRB)req);
    if (!NT_SUCCESS(status)) { c->Quarantined = TRUE; return status; }
    c->ServerOwner = NULL;
    c->Server = NULL;
    WdfObjectDereference(file);
    return STATUS_SUCCESS;
}

static NTSTATUS CloseChannel(PDHSCO_DEVICE_CONTEXT c)
{
    WDFFILEOBJECT file = c->ChannelOwner;
    struct _BRB_SCO_CLOSE_CHANNEL* req;
    NTSTATUS status = STATUS_SUCCESS;
    if (file == NULL) { return STATUS_SUCCESS; }
    if (!InterlockedCompareExchange(&DhscoGetChannelFile(file)->Disconnected, 0, 0)) {
        if (WasRemoved(c) || !c->ProfileInterfaceAcquired || c->Channel == NULL) {
            c->Quarantined = TRUE;
            return STATUS_DEVICE_NOT_READY;
        }
        req = (struct _BRB_SCO_CLOSE_CHANNEL*)c->ProfileInterface.BthAllocateBrb(
            BRB_SCO_CLOSE_CHANNEL, DHSCO_POOL_TAG);
        if (req == NULL) { c->Quarantined = TRUE; return STATUS_INSUFFICIENT_RESOURCES; }
        req->BtAddress = DhscoGetChannelFile(file)->Address;
        req->ChannelHandle = c->Channel;
        status = RunBrb(c, (PBRB)req, (ULONG)sizeof(*req), NULL, FALSE);
        c->ProfileInterface.BthFreeBrb((PBRB)req);
        if (InterlockedCompareExchange(&DhscoGetChannelFile(file)->Disconnected, 0, 0)) {
            status = STATUS_SUCCESS;
        }
    }
    if (!NT_SUCCESS(status)) { c->Quarantined = TRUE; return status; }
    c->Channel = NULL;
    c->ChannelOwner = NULL;
    WdfObjectDereference(file);
    return STATUS_SUCCESS;
}

NTSTATUS DhscoStopChannel(PDHSCO_DEVICE_CONTEXT c)
{
    NTSTATUS server = UnregisterServer(c);
    NTSTATUS channel = CloseChannel(c);
    return NT_SUCCESS(server) ? channel : server;
}

VOID DhscoEvtSurpriseRemoval(WDFDEVICE device)
{
    /* Return without waiting for control requests or closing a link.
     * The lower stack delivers the disconnect; removal/cleanup owns teardown.
     */
    InterlockedExchange(&DhscoGetDeviceContext(device)->SurpriseRemoved, 1);
}

NTSTATUS DhscoArmServer(PDHSCO_DEVICE_CONTEXT c, WDFFILEOBJECT file)
{
    DHSCO_CHANNEL_FILE* f = DhscoGetChannelFile(file);
    struct _BRB_SCO_REGISTER_SERVER* req;
    ULONG flags = 0;
    USHORT packets;
    NTSTATUS status;
    if (WasRemoved(c) || c->Quarantined || f->Attempted || c->ServerOwner ||
        c->ChannelOwner || !c->State.BindingPresent || !c->ProfileInterfaceAcquired) {
        return STATUS_INVALID_DEVICE_STATE;
    }
    status = DhscoQuerySystemCapabilities(c);
    if (!NT_SUCCESS(status)) { return status; }
    if (!(c->ScoDataFormats & SCO_DATA_FORMAT_CVSD)) { return STATUS_NOT_SUPPORTED; }
    packets = (USHORT)(c->ScoPacketTypes & (SCO_BASIC_MASK | SCO_EXT_MASK));
    if (!(c->ScoFeatures & SCO_FEATURE_SCO_LINKS)) { packets &= (USHORT)~SCO_BASIC_MASK; }
    if (!(c->ScoFeatures & SCO_FEATURE_ESCO_LINKS)) { packets &= (USHORT)~SCO_EXT_MASK; }
    if (packets & SCO_BASIC_MASK) { flags |= SCO_INDICATION_SCO_REQUEST; }
    if (packets & SCO_EXT_MASK) { flags |= SCO_INDICATION_ESCO_REQUEST; }
    if (!flags) { return STATUS_NOT_SUPPORTED; }

    req = (struct _BRB_SCO_REGISTER_SERVER*)c->ProfileInterface.BthAllocateBrb(
        BRB_SCO_REGISTER_SERVER, DHSCO_POOL_TAG);
    if (req == NULL) { return STATUS_INSUFFICIENT_RESOURCES; }
    f->Attempted = TRUE;
    f->Address = c->BoundBluetoothAddress;
    c->PacketMask = packets;
    req->BtAddress = f->Address;
    req->Reserved = 0;
    req->IndicationFlags = flags;
    req->IndicationCallback = OnServerEvent;
    req->IndicationCallbackContext = file;
    req->ReferenceObject = WdfDeviceWdmGetDeviceObject(c->Device);
    req->ServerHandle = NULL;
    WdfObjectReference(file);
    c->ServerOwner = file;
    InterlockedExchange(&f->Listening, 1);
    status = RunBrb(c, (PBRB)req, (ULONG)sizeof(*req), NULL, FALSE);
    c->Server = req->ServerHandle;
    c->ProfileInterface.BthFreeBrb((PBRB)req);
    if (NT_SUCCESS(status) && c->Server == NULL) { status = STATUS_DEVICE_PROTOCOL_ERROR; }
    if (!NT_SUCCESS(status)) {
        InterlockedExchange(&f->Listening, 0);
        if (c->Server != NULL || Uncertain(status)) { c->Quarantined = TRUE; }
        else { c->ServerOwner = NULL; WdfObjectDereference(file); }
    }
    return status;
}

VOID DhscoPollChannel(PDHSCO_DEVICE_CONTEXT c, WDFFILEOBJECT file, DHSCO_CHANNEL_REPORT* report)
{
    DHSCO_CHANNEL_FILE* f = DhscoGetChannelFile(file);
    struct _BRB_SCO_OPEN_CHANNEL* response;
    struct _BRB_SCO_GET_CHANNEL_INFO* info;
    USHORT packets;
    NTSTATUS status = STATUS_INVALID_DEVICE_STATE, cleanup;
    RtlZeroMemory(report, sizeof(*report));
    report->Header.Size = (ULONG)sizeof(*report);
    report->Header.Version = DHSCO_ABI_VERSION;
    report->Stage = DHSCO_CHANNEL_WAITING;
    report->BluetoothStatus = MAXULONG;
    report->TransferUnit = c->ScoTransferUnit;

    if (WasRemoved(c) || c->Quarantined || c->ServerOwner != file || c->Server == NULL ||
        c->ChannelOwner != NULL || !c->ProfileInterfaceAcquired) { goto Done; }
    if (InterlockedCompareExchange(&f->Pending, 2, 1) != 1) {
        status = STATUS_SUCCESS;
        goto Done;
    }
    InterlockedExchange(&f->Listening, 0);
    report->Stage = DHSCO_CHANNEL_RESPONSE;
    c->State.AudioState = DHSCO_AUDIO_OPENING;
    packets = (USHORT)(c->PacketMask & (f->LinkType == ScoLinkType ? SCO_BASIC_MASK :
        f->LinkType == eScoLinkType ? SCO_EXT_MASK : 0));
    response = (struct _BRB_SCO_OPEN_CHANNEL*)c->ProfileInterface.BthAllocateBrb(
        BRB_SCO_OPEN_CHANNEL_RESPONSE, DHSCO_POOL_TAG);
    if (response == NULL) { status = STATUS_INSUFFICIENT_RESOURCES; goto Cleanup; }
    response->BtAddress = f->Address;
    response->ChannelHandle = f->IncomingHandle;
    response->Response = packets ? SCO_CONNECT_RSP_RESPONSE_SUCCESS : SCO_CONNECT_RSP_RESPONSE_NO_RESOURCES;
    response->PacketType = packets;
    response->TransmitBandwidth = 8000;
    response->ReceiveBandwidth = 8000;
    response->MaxLatency = 0xffff;
    response->ContentFormat = SCO_CVSD_VOICE;
    response->Reserved = 0;
    response->RetransmissionEffort = SCO_RETRANSMISSION_DONT_CARE;
    response->ChannelFlags = SCO_CF_LINK_AUTHENTICATED | SCO_CF_LINK_ENCRYPTED;
    response->CallbackFlags = SCO_CALLBACK_DISCONNECT;
    response->Callback = OnChannelEvent;
    response->CallbackContext = file;
    response->ReferenceObject = WdfDeviceWdmGetDeviceObject(c->Device);
    if (packets) { WdfObjectReference(file); c->ChannelOwner = file; }
    status = RunBrb(c, (PBRB)response, (ULONG)sizeof(*response), report, FALSE);
    if (packets && NT_SUCCESS(status)) {
        c->Channel = response->ChannelHandle;
        if (c->Channel == NULL) { status = STATUS_DEVICE_PROTOCOL_ERROR; }
    }
    c->ProfileInterface.BthFreeBrb((PBRB)response);
    if (packets && !NT_SUCCESS(status)) {
        /* Never use an incoming request handle as proof of a live channel. */
        if (Uncertain(status)) { c->Quarantined = TRUE; }
        else { c->ChannelOwner = NULL; WdfObjectDereference(file); }
    }
    if (!NT_SUCCESS(status)) { goto Cleanup; }
    if (!packets) { status = STATUS_NOT_SUPPORTED; goto Cleanup; }
    report->Stage = DHSCO_CHANNEL_QUERY;
    info = (struct _BRB_SCO_GET_CHANNEL_INFO*)c->ProfileInterface.BthAllocateBrb(
        BRB_SCO_GET_CHANNEL_INFO, DHSCO_POOL_TAG);
    if (info == NULL) { status = STATUS_INSUFFICIENT_RESOURCES; goto Cleanup; }
    info->BtAddress = f->Address;
    info->ChannelHandle = c->Channel;
    status = RunBrb(c, (PBRB)info, (ULONG)sizeof(*info), report, FALSE);
    if (NT_SUCCESS(status)) {
        report->LinkType = (ULONG)info->LinkType;
        report->PacketType = info->PacketType;
        report->ContentFormat = info->ContentFormat;
        report->TransmitBandwidth = info->TransmitBandwidth;
        report->ReceiveBandwidth = info->ReceiveBandwidth;
        report->ChannelFlags = info->ChannelFlags;
        if (!(info->PacketType & packets) || info->ContentFormat != SCO_CVSD_VOICE ||
            !(info->ChannelFlags & SCO_CF_LINK_ENCRYPTED) || info->LinkType != f->LinkType) {
            status = STATUS_NOT_SUPPORTED;
        }
    }
    c->ProfileInterface.BthFreeBrb((PBRB)info);
    if (InterlockedCompareExchange(&f->Disconnected, 0, 0)) { status = STATUS_DEVICE_NOT_CONNECTED; }

Cleanup:
    cleanup = UnregisterServer(c);
    if (NT_SUCCESS(status) && !NT_SUCCESS(cleanup)) {
        status = cleanup;
        report->Stage = DHSCO_CHANNEL_CLEANUP;
        report->SubmissionStatus = 0;
        report->BrbStatus = 0;
        report->BluetoothStatus = MAXULONG;
    }
    if (NT_SUCCESS(status)) {
        report->Stage = DHSCO_CHANNEL_READY;
        c->State.AudioState = DHSCO_AUDIO_CHANNEL_READY;
    } else {
        (VOID)CloseChannel(c);
        c->State.AudioState = DHSCO_AUDIO_ERROR;
    }
Done:
    report->OperationStatus = status;
    c->State.LastOperationStatus = status;
}
#endif
