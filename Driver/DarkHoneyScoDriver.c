#include <initguid.h>
#include "DarkHoneyScoInternal.h"

/* No WPP/ETW/DbgPrint audio or caller-data logging is present in this driver. */

static VOID DhscoInitializeHeader(_Out_ DHSCO_HEADER* Header, _In_ ULONG Size)
{
    Header->Size = Size;
    Header->Version = DHSCO_ABI_VERSION;
}

static NTSTATUS DhscoValidateHeader(
    _In_ WDFREQUEST Request,
    _In_ size_t ExactSize,
    _Outptr_ PVOID* Buffer)
{
    NTSTATUS status;
    size_t length;
    DHSCO_HEADER* header;

    status = WdfRequestRetrieveInputBuffer(Request, ExactSize, Buffer, &length);
    if (!NT_SUCCESS(status)) { return status; }
    if (length != ExactSize) { return STATUS_INFO_LENGTH_MISMATCH; }
    header = (DHSCO_HEADER*)*Buffer;
    if (header->Size != ExactSize) { return STATUS_INFO_LENGTH_MISMATCH; }
    if (header->Version != DHSCO_ABI_VERSION) { return STATUS_REVISION_MISMATCH; }
    return STATUS_SUCCESS;
}

static NTSTATUS DhscoCopyOutput(
    _In_ WDFREQUEST Request,
    _In_reads_bytes_(Size) const VOID* Source,
    _In_ size_t Size,
    _Out_ size_t* Information)
{
    NTSTATUS status;
    PVOID output;
    status = WdfRequestRetrieveOutputBuffer(Request, Size, &output, NULL);
    if (!NT_SUCCESS(status)) { return status; }
    RtlCopyMemory(output, Source, Size);
    *Information = Size;
    return STATUS_SUCCESS;
}

_IRQL_requires_(PASSIVE_LEVEL)
VOID DhscoInvalidateBinding(_Inout_ PDHSCO_DEVICE_CONTEXT Context, _In_ NTSTATUS Reason)
{
#ifdef DHSCO_EXPERIMENTAL_CHANNEL
    NTSTATUS cleanup = DhscoStopChannel(Context);
    if (!NT_SUCCESS(cleanup)) { Reason = cleanup; }
#endif
    RtlSecureZeroMemory(&Context->BoundBluetoothAddress, sizeof(Context->BoundBluetoothAddress));
    RtlSecureZeroMemory(&Context->BoundCallId, sizeof(Context->BoundCallId));
    Context->State.BindingPresent = FALSE;
    Context->State.AudioState = DHSCO_AUDIO_UNBOUND;
    Context->State.LastOperationStatus = Reason;
    if (Context->State.BindingGeneration != MAXULONGLONG) { Context->State.BindingGeneration++; }
}

NTSTATUS DriverEntry(_In_ PDRIVER_OBJECT DriverObject, _In_ PUNICODE_STRING RegistryPath)
{
    WDF_DRIVER_CONFIG config;
    WDF_DRIVER_CONFIG_INIT(&config, DhscoEvtDeviceAdd);
    return WdfDriverCreate(DriverObject, RegistryPath, WDF_NO_OBJECT_ATTRIBUTES, &config, WDF_NO_HANDLE);
}

NTSTATUS DhscoEvtDeviceAdd(_In_ WDFDRIVER Driver, _Inout_ PWDFDEVICE_INIT DeviceInit)
{
    NTSTATUS status;
    WDFDEVICE device;
    PDHSCO_DEVICE_CONTEXT context;
    WDF_OBJECT_ATTRIBUTES attributes;
    WDF_PNPPOWER_EVENT_CALLBACKS pnpCallbacks;
    WDF_FILEOBJECT_CONFIG fileConfig;
    WDF_IO_QUEUE_CONFIG queueConfig;

    UNREFERENCED_PARAMETER(Driver);
    WdfDeviceInitSetDeviceType(DeviceInit, FILE_DEVICE_UNKNOWN);
    WdfDeviceInitSetCharacteristics(DeviceInit, FILE_DEVICE_SECURE_OPEN, TRUE);
    WdfDeviceInitSetExclusive(DeviceInit, TRUE);
    WdfDeviceInitSetIoType(DeviceInit, WdfDeviceIoBuffered);

    WDF_PNPPOWER_EVENT_CALLBACKS_INIT(&pnpCallbacks);
    pnpCallbacks.EvtDevicePrepareHardware = DhscoEvtPrepareHardware;
    pnpCallbacks.EvtDeviceReleaseHardware = DhscoEvtReleaseHardware;
    pnpCallbacks.EvtDeviceD0Entry = DhscoEvtD0Entry;
    pnpCallbacks.EvtDeviceD0Exit = DhscoEvtD0Exit;
#ifdef DHSCO_EXPERIMENTAL_CHANNEL
    pnpCallbacks.EvtDeviceSurpriseRemoval = DhscoEvtSurpriseRemoval;
#endif
    WdfDeviceInitSetPnpPowerEventCallbacks(DeviceInit, &pnpCallbacks);

    WDF_FILEOBJECT_CONFIG_INIT(&fileConfig, DhscoEvtFileCreate, WDF_NO_EVENT_CALLBACK, DhscoEvtFileCleanup);
#ifdef DHSCO_EXPERIMENTAL_CHANNEL
    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&attributes, DHSCO_CHANNEL_FILE);
#else
    WDF_OBJECT_ATTRIBUTES_INIT(&attributes);
#endif
    attributes.ExecutionLevel = WdfExecutionLevelPassive;
    WdfDeviceInitSetFileObjectConfig(DeviceInit, &fileConfig, &attributes);

    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&attributes, DHSCO_DEVICE_CONTEXT);
    attributes.ExecutionLevel = WdfExecutionLevelPassive;
    status = WdfDeviceCreate(&DeviceInit, &attributes, &device);
    if (!NT_SUCCESS(status)) { return status; }
    context = DhscoGetDeviceContext(device);
    context->Device = device;
    context->State.DeviceState = DHSCO_DEVICE_NOT_STARTED;
    context->State.AudioState = DHSCO_AUDIO_UNBOUND;
    context->State.BindingGeneration = 1;
    context->State.LastOperationStatus = STATUS_DEVICE_NOT_READY;
    DhscoInitializeHeader(&context->State.Header, sizeof(context->State));
    DhscoInitializeHeader(&context->Capabilities.Header, sizeof(context->Capabilities));
    context->Capabilities.ImplementedFeatures = DHSCO_IMPLEMENTED_FEATURES;
    context->Capabilities.EnabledFeatures = DHSCO_ENABLED_FEATURES;
    context->Capabilities.ScoHardwareSupport = DHSCO_SCO_SUPPORT_UNKNOWN;
    context->Capabilities.LastScoSystemInfoStatus = STATUS_DEVICE_NOT_READY;

    WDF_OBJECT_ATTRIBUTES_INIT(&attributes);
    attributes.ParentObject = device;
    status = WdfWaitLockCreate(&attributes, &context->StateLock);
    if (!NT_SUCCESS(status)) { return status; }

    WDF_IO_QUEUE_CONFIG_INIT_DEFAULT_QUEUE(&queueConfig, WdfIoQueueDispatchSequential);
    queueConfig.PowerManaged = WdfTrue;
    queueConfig.EvtIoDeviceControl = DhscoEvtIoDeviceControl;
    status = WdfIoQueueCreate(device, &queueConfig, WDF_NO_OBJECT_ATTRIBUTES, WDF_NO_HANDLE);
    if (!NT_SUCCESS(status)) { return status; }

    /* The INF permits SYSTEM/admin writes and interactive-user reads.
     * No remote HFP service GUID is declared by this driver.
     */
    return WdfDeviceCreateDeviceInterface(device, &GUID_DEVINTERFACE_DARKHONEY_SCO, NULL);
}

NTSTATUS DhscoEvtPrepareHardware(
    _In_ WDFDEVICE Device,
    _In_ WDFCMRESLIST ResourcesRaw,
    _In_ WDFCMRESLIST ResourcesTranslated)
{
    PDHSCO_DEVICE_CONTEXT context = DhscoGetDeviceContext(Device);
    NTSTATUS status;
    UNREFERENCED_PARAMETER(ResourcesRaw);
    UNREFERENCED_PARAMETER(ResourcesTranslated);

    WdfWaitLockAcquire(context->StateLock, NULL);
    context->State.DeviceState = DHSCO_DEVICE_NOT_STARTED;
    DhscoInvalidateBinding(context, STATUS_DEVICE_NOT_READY);
    DhscoReleaseBluetoothInterface(context);
    status = DhscoAcquireBluetoothInterface(context);
    if (NT_SUCCESS(status)) { status = DhscoQuerySystemCapabilities(context); }
    context->State.LastOperationStatus = status;
    context->State.DeviceState = DHSCO_DEVICE_READY;
    WdfWaitLockRelease(context->StateLock);

    /* Keep the private diagnostic interface queryable even if the lower stack
     * lacks SCO. The reported NTSTATUS/support fields preserve that failure;
     * no SCO opening or streaming operation is enabled by this return value.
     */
    return STATUS_SUCCESS;
}

NTSTATUS DhscoEvtReleaseHardware(_In_ WDFDEVICE Device, _In_ WDFCMRESLIST ResourcesTranslated)
{
    PDHSCO_DEVICE_CONTEXT context = DhscoGetDeviceContext(Device);
    UNREFERENCED_PARAMETER(ResourcesTranslated);
    WdfWaitLockAcquire(context->StateLock, NULL);
    context->State.DeviceState = DHSCO_DEVICE_STOPPING;
    DhscoInvalidateBinding(context, STATUS_DEVICE_REMOVED);
    DhscoReleaseBluetoothInterface(context);
    context->State.DeviceState = DHSCO_DEVICE_REMOVED;
    WdfWaitLockRelease(context->StateLock);
    return STATUS_SUCCESS;
}

NTSTATUS DhscoEvtD0Entry(_In_ WDFDEVICE Device, _In_ WDF_POWER_DEVICE_STATE PreviousState)
{
    PDHSCO_DEVICE_CONTEXT context = DhscoGetDeviceContext(Device);
    UNREFERENCED_PARAMETER(PreviousState);
    WdfWaitLockAcquire(context->StateLock, NULL);
    context->State.DeviceState = DHSCO_DEVICE_READY;
    WdfWaitLockRelease(context->StateLock);
    return STATUS_SUCCESS;
}

NTSTATUS DhscoEvtD0Exit(_In_ WDFDEVICE Device, _In_ WDF_POWER_DEVICE_STATE TargetState)
{
    PDHSCO_DEVICE_CONTEXT context = DhscoGetDeviceContext(Device);
    UNREFERENCED_PARAMETER(TargetState);
    WdfWaitLockAcquire(context->StateLock, NULL);
    context->State.DeviceState = DHSCO_DEVICE_STOPPING;
    DhscoInvalidateBinding(context, STATUS_POWER_STATE_INVALID);
    WdfWaitLockRelease(context->StateLock);
    return STATUS_SUCCESS;
}

VOID DhscoEvtFileCreate(_In_ WDFDEVICE Device, _In_ WDFREQUEST Request, _In_ WDFFILEOBJECT FileObject)
{
    PDHSCO_DEVICE_CONTEXT context = DhscoGetDeviceContext(Device);
    NTSTATUS status;
    WdfWaitLockAcquire(context->StateLock, NULL);
    if (context->ExclusiveHandleOpen) { status = STATUS_SHARING_VIOLATION; }
#ifdef DHSCO_EXPERIMENTAL_CHANNEL
    else if (context->Quarantined || InterlockedCompareExchange(&context->SurpriseRemoved, 0, 0)) { status = STATUS_DEVICE_NOT_READY; }
#endif
    else if (context->State.DeviceState != DHSCO_DEVICE_READY) { status = STATUS_DEVICE_NOT_READY; }
    else { context->ExclusiveHandleOpen = TRUE; context->OwnerFileObject = FileObject; status = STATUS_SUCCESS; }
    WdfWaitLockRelease(context->StateLock);
    WdfRequestComplete(Request, status);
}

VOID DhscoEvtFileCleanup(_In_ WDFFILEOBJECT FileObject)
{
    PDHSCO_DEVICE_CONTEXT context = DhscoGetDeviceContext(WdfFileObjectGetDevice(FileObject));
    WdfWaitLockAcquire(context->StateLock, NULL);
    if (context->OwnerFileObject == FileObject)
    {
        DhscoInvalidateBinding(context, STATUS_CANCELLED);
        context->ExclusiveHandleOpen = FALSE;
        context->OwnerFileObject = NULL;
    }
    WdfWaitLockRelease(context->StateLock);
}

VOID DhscoEvtIoDeviceControl(
    _In_ WDFQUEUE Queue,
    _In_ WDFREQUEST Request,
    _In_ size_t OutputBufferLength,
    _In_ size_t InputBufferLength,
    _In_ ULONG IoControlCode)
{
    PDHSCO_DEVICE_CONTEXT context = DhscoGetDeviceContext(WdfIoQueueGetDevice(Queue));
    NTSTATUS status = STATUS_INVALID_DEVICE_REQUEST;
    size_t information = 0;
    PVOID input = NULL;
    PVOID output = NULL;
    DHSCO_BIND_TARGET bind;
    DHSCO_BOUND_REQUEST bound;
#ifdef DHSCO_EXPERIMENTAL_CHANNEL
    DHSCO_CHANNEL_REPORT report;
#endif
    GUID nullGuid = { 0 };

    UNREFERENCED_PARAMETER(OutputBufferLength);
    UNREFERENCED_PARAMETER(InputBufferLength);
    WdfWaitLockAcquire(context->StateLock, NULL);
    if (!context->ExclusiveHandleOpen || context->OwnerFileObject != WdfRequestGetFileObject(Request) ||
        context->State.DeviceState != DHSCO_DEVICE_READY)
    {
        status = STATUS_DEVICE_NOT_READY;
        goto Complete;
    }

    switch (IoControlCode)
    {
    case IOCTL_DHSCO_GET_CAPABILITIES:
        status = DhscoValidateHeader(Request, sizeof(DHSCO_HEADER), &input);
        if (NT_SUCCESS(status)) { status = DhscoCopyOutput(Request, &context->Capabilities, sizeof(context->Capabilities), &information); }
        break;

    case IOCTL_DHSCO_GET_STATE:
        status = DhscoValidateHeader(Request, sizeof(DHSCO_HEADER), &input);
        if (NT_SUCCESS(status)) { status = DhscoCopyOutput(Request, &context->State, sizeof(context->State), &information); }
        break;

    case IOCTL_DHSCO_BIND_TARGET:
        status = DhscoValidateHeader(Request, sizeof(DHSCO_BIND_TARGET), &input);
        if (!NT_SUCCESS(status)) { break; }
        RtlCopyMemory(&bind, input, sizeof(bind));
#ifdef DHSCO_EXPERIMENTAL_CHANNEL
        if (context->Quarantined || context->ServerOwner || context->ChannelOwner ||
            DhscoGetChannelFile(context->OwnerFileObject)->Attempted ||
            InterlockedCompareExchange(&context->SurpriseRemoved, 0, 0))
        { status = STATUS_DEVICE_BUSY; break; }
#endif
        status = WdfRequestRetrieveOutputBuffer(Request, sizeof(DHSCO_STATE), &output, NULL);
        if (!NT_SUCCESS(status)) { RtlSecureZeroMemory(&bind, sizeof(bind)); break; }
        if (bind.Flags != 0 || bind.Reserved != 0 || bind.BluetoothAddress == 0 ||
            (bind.BluetoothAddress >> 48) != 0 || RtlEqualMemory(&bind.CallBindingId, &nullGuid, sizeof(GUID)))
        { status = STATUS_INVALID_PARAMETER; break; }
        if (bind.ExpectedGeneration != context->State.BindingGeneration)
        { status = STATUS_REVISION_MISMATCH; break; }
        if (!context->ProfileInterfaceAcquired || context->Capabilities.ScoHardwareSupport != DHSCO_SCO_SUPPORT_SUPPORTED)
        { status = STATUS_NOT_SUPPORTED; break; }
        if (context->State.BindingGeneration == MAXULONGLONG)
        { status = STATUS_INTEGER_OVERFLOW; break; }
        /* Bookkeeping only. A successfully bound target is not an SCO channel. */
        context->BoundBluetoothAddress = (BTH_ADDR)bind.BluetoothAddress;
        context->BoundCallId = bind.CallBindingId;
        context->State.BindingGeneration++;
        context->State.BindingPresent = TRUE;
        context->State.AudioState = DHSCO_AUDIO_BOUND;
        context->State.LastOperationStatus = STATUS_SUCCESS;
        status = DhscoCopyOutput(Request, &context->State, sizeof(context->State), &information);
        RtlSecureZeroMemory(&bind, sizeof(bind));
        break;

    case IOCTL_DHSCO_REGISTER_SERVER:
    case IOCTL_DHSCO_STOP_AUDIO:
        status = DhscoValidateHeader(Request, sizeof(DHSCO_BOUND_REQUEST), &input);
        if (!NT_SUCCESS(status)) { break; }
        RtlCopyMemory(&bound, input, sizeof(bound));
        if (bound.ExpectedGeneration != context->State.BindingGeneration)
        { status = STATUS_REVISION_MISMATCH; break; }
        if (IoControlCode == IOCTL_DHSCO_STOP_AUDIO)
        {
            status = WdfRequestRetrieveOutputBuffer(Request, sizeof(DHSCO_STATE), &output, NULL);
            if (!NT_SUCCESS(status)) { break; }
            DhscoInvalidateBinding(context, STATUS_SUCCESS);
            if (!NT_SUCCESS(context->State.LastOperationStatus)) {
                status = context->State.LastOperationStatus;
                context->State.AudioState = DHSCO_AUDIO_ERROR;
                break;
            }
            context->State.AudioState = DHSCO_AUDIO_CLOSED;
            status = DhscoCopyOutput(Request, &context->State, sizeof(context->State), &information);
        }
        else
        {
#ifdef DHSCO_EXPERIMENTAL_CHANNEL
            status = WdfRequestRetrieveOutputBuffer(Request, sizeof(DHSCO_STATE), &output, NULL);
            if (!NT_SUCCESS(status)) { break; }
            status = DhscoArmServer(context, context->OwnerFileObject);
            context->State.LastOperationStatus = status;
            context->State.AudioState = NT_SUCCESS(status) ? DHSCO_AUDIO_REGISTERED : DHSCO_AUDIO_ERROR;
            if (NT_SUCCESS(status)) {
                status = DhscoCopyOutput(Request, &context->State, sizeof(context->State), &information);
            }
#else
            context->State.AudioState = DHSCO_AUDIO_BLOCKED;
            context->State.LastOperationStatus = STATUS_NOT_SUPPORTED;
            status = STATUS_NOT_SUPPORTED;
#endif
        }
        break;

#ifdef DHSCO_EXPERIMENTAL_CHANNEL
    case IOCTL_DHSCO_POLL_CHANNEL:
        status = DhscoValidateHeader(Request, sizeof(DHSCO_BOUND_REQUEST), &input);
        if (!NT_SUCCESS(status)) { break; }
        RtlCopyMemory(&bound, input, sizeof(bound));
        if (bound.ExpectedGeneration != context->State.BindingGeneration)
        { status = STATUS_REVISION_MISMATCH; break; }
        status = WdfRequestRetrieveOutputBuffer(Request, sizeof(report), &output, NULL);
        if (!NT_SUCCESS(status)) { break; }
        DhscoPollChannel(context, context->OwnerFileObject, &report);
        status = DhscoCopyOutput(Request, &report, sizeof(report), &information);
        break;
#endif

    case IOCTL_DHSCO_READ_AUDIO:
    case IOCTL_DHSCO_WRITE_AUDIO:
        /* No simulated frames, default-microphone data, or successful no-ops. */
        status = STATUS_NOT_SUPPORTED;
        break;

    default:
        status = STATUS_INVALID_DEVICE_REQUEST;
        break;
    }

Complete:
    RtlSecureZeroMemory(&bind, sizeof(bind));
    WdfWaitLockRelease(context->StateLock);
    WdfRequestCompleteWithInformation(Request, status, NT_SUCCESS(status) ? information : 0);
}
