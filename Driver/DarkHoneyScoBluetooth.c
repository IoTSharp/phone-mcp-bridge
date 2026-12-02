#include "DarkHoneyScoInternal.h"

_IRQL_requires_(PASSIVE_LEVEL)
NTSTATUS DhscoAcquireBluetoothInterface(_Inout_ PDHSCO_DEVICE_CONTEXT Context)
{
    NTSTATUS status;

    RtlZeroMemory(&Context->ProfileInterface, sizeof(Context->ProfileInterface));
    Context->Capabilities.BluetoothInterfaceVersion = 0;
    Context->Capabilities.ScoHardwareSupport = DHSCO_SCO_SUPPORT_UNKNOWN;
    status = WdfFdoQueryForInterface(
        Context->Device,
        &GUID_BTHDDI_PROFILE_DRIVER_INTERFACE,
        (PINTERFACE)&Context->ProfileInterface,
        (USHORT)sizeof(Context->ProfileInterface),
        BTHDDI_PROFILE_DRIVER_INTERFACE_VERSION_FOR_QI,
        NULL);
    Context->Capabilities.LastScoSystemInfoStatus = status;
    if (!NT_SUCCESS(status))
    {
        RtlZeroMemory(&Context->ProfileInterface, sizeof(Context->ProfileInterface));
        return status;
    }

    /* QueryInterface supplies a referenced INTERFACE; balance it exactly once. */
    Context->ProfileInterfaceAcquired = TRUE;
    if (Context->ProfileInterface.Interface.Size < sizeof(BTH_PROFILE_DRIVER_INTERFACE) ||
        Context->ProfileInterface.Interface.Version != BTHDDI_PROFILE_DRIVER_INTERFACE_VERSION_FOR_QI ||
        Context->ProfileInterface.BthAllocateBrb == NULL ||
        Context->ProfileInterface.BthFreeBrb == NULL ||
        Context->ProfileInterface.Interface.InterfaceDereference == NULL)
    {
        DhscoReleaseBluetoothInterface(Context);
        Context->Capabilities.LastScoSystemInfoStatus = STATUS_INVALID_DEVICE_STATE;
        return STATUS_INVALID_DEVICE_STATE;
    }
    Context->Capabilities.BluetoothInterfaceVersion = Context->ProfileInterface.Interface.Version;
    return STATUS_SUCCESS;
}

_IRQL_requires_(PASSIVE_LEVEL)
VOID DhscoReleaseBluetoothInterface(_Inout_ PDHSCO_DEVICE_CONTEXT Context)
{
    if (Context->ProfileInterfaceAcquired)
    {
        PINTERFACE_DEREFERENCE dereference = Context->ProfileInterface.Interface.InterfaceDereference;
        PVOID referenceContext = Context->ProfileInterface.Interface.Context;
        Context->ProfileInterfaceAcquired = FALSE;
        if (dereference != NULL) { dereference(referenceContext); }
    }
    RtlZeroMemory(&Context->ProfileInterface, sizeof(Context->ProfileInterface));
    Context->Capabilities.BluetoothInterfaceVersion = 0;
    Context->Capabilities.ScoHardwareSupport = DHSCO_SCO_SUPPORT_UNKNOWN;
    Context->Capabilities.LastScoSystemInfoStatus = STATUS_DEVICE_NOT_READY;
    Context->ScoFeatures = 0;
    Context->ScoMaxChannels = 0;
    Context->ScoTransferUnit = 0;
    Context->ScoPacketTypes = 0;
    Context->ScoDataFormats = 0;
}

_IRQL_requires_(PASSIVE_LEVEL)
NTSTATUS DhscoQuerySystemCapabilities(_Inout_ PDHSCO_DEVICE_CONTEXT Context)
{
    NTSTATUS status;
    PBRB brb;
    WDF_MEMORY_DESCRIPTOR brbMemory;
    WDF_REQUEST_SEND_OPTIONS options;

    if (!Context->ProfileInterfaceAcquired)
    {
        Context->Capabilities.LastScoSystemInfoStatus = STATUS_DEVICE_NOT_READY;
        return STATUS_DEVICE_NOT_READY;
    }

    brb = Context->ProfileInterface.BthAllocateBrb(BRB_SCO_GET_SYSTEM_INFO, DHSCO_POOL_TAG);
    if (brb == NULL)
    {
        Context->Capabilities.LastScoSystemInfoStatus = STATUS_INSUFFICIENT_RESOURCES;
        return STATUS_INSUFFICIENT_RESOURCES;
    }

    /* The official BRB header says the BRB pointer belongs in Argument1 of
     * IRP_MJ_INTERNAL_DEVICE_CONTROL / IOCTL_INTERNAL_BTH_SUBMIT_BRB.
     * Only system capability information is requested; no remote SCO request.
     */
    WDF_MEMORY_DESCRIPTOR_INIT_BUFFER(&brbMemory, brb, sizeof(struct _BRB_SCO_GET_SYSTEM_INFO));
    WDF_REQUEST_SEND_OPTIONS_INIT(&options, WDF_REQUEST_SEND_OPTION_TIMEOUT);
    WDF_REQUEST_SEND_OPTIONS_SET_TIMEOUT(&options, WDF_REL_TIMEOUT_IN_SEC(5));
    status = WdfIoTargetSendInternalIoctlOthersSynchronously(
        WdfDeviceGetIoTarget(Context->Device),
        WDF_NO_HANDLE,
        IOCTL_INTERNAL_BTH_SUBMIT_BRB,
        &brbMemory,
        NULL,
        NULL,
        &options,
        NULL);

    if (NT_SUCCESS(status) && !NT_SUCCESS(brb->BrbHeader.Status)) { status = brb->BrbHeader.Status; }
    if (NT_SUCCESS(status) && brb->BrbHeader.BtStatus != BTH_ERROR_SUCCESS) { status = STATUS_DEVICE_PROTOCOL_ERROR; }

    Context->Capabilities.LastScoSystemInfoStatus = status;
    Context->Capabilities.ScoHardwareSupport = DHSCO_SCO_SUPPORT_UNKNOWN;
    if (NT_SUCCESS(status))
    {
        const struct _BRB_SCO_GET_SYSTEM_INFO* info = &brb->BrbScoGetSystemInfo;
        Context->ScoFeatures = info->Features;
        Context->ScoMaxChannels = info->MaxChannels;
        Context->ScoTransferUnit = info->TransferUnit;
        Context->ScoPacketTypes = info->PacketTypes;
        Context->ScoDataFormats = info->DataFormats;
        Context->Capabilities.ScoHardwareSupport =
            (info->Features & (SCO_FEATURE_SCO_LINKS | SCO_FEATURE_ESCO_LINKS)) != 0 ?
            DHSCO_SCO_SUPPORT_SUPPORTED : DHSCO_SCO_SUPPORT_NOT_SUPPORTED;
    }

    Context->ProfileInterface.BthFreeBrb(brb);
    return status;
}
