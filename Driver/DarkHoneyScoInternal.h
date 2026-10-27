#pragma once

#include <ntddk.h>
#include <wdf.h>
#include <bthdef.h>
#include <bthioctl.h>
#include <bthddi.h>
#include <bthguid.h>
#include "DarkHoneyScoContract.h"

#define DHSCO_POOL_TAG 'cShD'

/* Audio remains disabled until registration ownership, asynchronous callback
 * lifetime and removal/cancellation have been verified on an isolated device.
 * This build contains a real capability query and local binding state only.
 */
#define DHSCO_IMPLEMENTED_FEATURES \
    (DHSCO_FEATURE_QUERY_CAPABILITIES | DHSCO_FEATURE_QUERY_STATE | DHSCO_FEATURE_BIND_TARGET)
#define DHSCO_ENABLED_FEATURES DHSCO_IMPLEMENTED_FEATURES

typedef struct _DHSCO_DEVICE_CONTEXT {
    WDFDEVICE Device;
    WDFWAITLOCK StateLock;
    BTH_PROFILE_DRIVER_INTERFACE ProfileInterface;
    BOOLEAN ProfileInterfaceAcquired;
    BOOLEAN ExclusiveHandleOpen;
    WDFFILEOBJECT OwnerFileObject;
    DHSCO_CAPABILITIES Capabilities;
    DHSCO_STATE State;
    BTH_ADDR BoundBluetoothAddress;
    GUID BoundCallId;
    ULONG ScoFeatures;
    ULONG ScoMaxChannels;
    ULONG ScoTransferUnit;
    USHORT ScoPacketTypes;
    USHORT ScoDataFormats;
} DHSCO_DEVICE_CONTEXT, *PDHSCO_DEVICE_CONTEXT;

WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(DHSCO_DEVICE_CONTEXT, DhscoGetDeviceContext);

DRIVER_INITIALIZE DriverEntry;
EVT_WDF_DRIVER_DEVICE_ADD DhscoEvtDeviceAdd;
EVT_WDF_DEVICE_PREPARE_HARDWARE DhscoEvtPrepareHardware;
EVT_WDF_DEVICE_RELEASE_HARDWARE DhscoEvtReleaseHardware;
EVT_WDF_DEVICE_D0_ENTRY DhscoEvtD0Entry;
EVT_WDF_DEVICE_D0_EXIT DhscoEvtD0Exit;
EVT_WDF_IO_QUEUE_IO_DEVICE_CONTROL DhscoEvtIoDeviceControl;
EVT_WDF_DEVICE_FILE_CREATE DhscoEvtFileCreate;
EVT_WDF_FILE_CLEANUP DhscoEvtFileCleanup;

_IRQL_requires_(PASSIVE_LEVEL)
NTSTATUS DhscoAcquireBluetoothInterface(_Inout_ PDHSCO_DEVICE_CONTEXT Context);

_IRQL_requires_(PASSIVE_LEVEL)
VOID DhscoReleaseBluetoothInterface(_Inout_ PDHSCO_DEVICE_CONTEXT Context);

_IRQL_requires_(PASSIVE_LEVEL)
NTSTATUS DhscoQuerySystemCapabilities(_Inout_ PDHSCO_DEVICE_CONTEXT Context);

_IRQL_requires_(PASSIVE_LEVEL)
VOID DhscoInvalidateBinding(_Inout_ PDHSCO_DEVICE_CONTEXT Context, _In_ NTSTATUS Reason);
