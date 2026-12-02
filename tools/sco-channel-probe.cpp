// Standalone Windows SCO channel qualification; no audio or call control.
// Uses the MIT Phone MCP Bridge driver ABI. Build with the x64 Windows SDK.
// It never installs a driver or changes system Bluetooth/signing policy.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <winioctl.h>
#include <bluetoothapis.h>
#include <setupapi.h>
#include <objbase.h>
#include <cstdint>
#include <cstddef>
#include <cstdio>
#include <cwchar>
#include <string>
#include <vector>
#include <stdexcept>

namespace {
constexpr GUID DeviceInterface{0x0f629e50,0x1545,0x46f5,{0xb9,0x07,0xdb,0x19,0xe7,0x36,0x98,0x08}};
constexpr GUID LocalService{0xa7e81487,0x8239,0x4b38,{0xa7,0xa1,0x82,0x67,0xc7,0x55,0x9f,0x34}};
constexpr DWORD queryCaps=CTL_CODE(FILE_DEVICE_UNKNOWN,0x800,METHOD_BUFFERED,FILE_READ_DATA);
constexpr DWORD queryState=CTL_CODE(FILE_DEVICE_UNKNOWN,0x801,METHOD_BUFFERED,FILE_READ_DATA);
constexpr DWORD bindTarget=CTL_CODE(FILE_DEVICE_UNKNOWN,0x802,METHOD_BUFFERED,FILE_READ_DATA|FILE_WRITE_DATA);
constexpr DWORD registerServer=CTL_CODE(FILE_DEVICE_UNKNOWN,0x803,METHOD_BUFFERED,FILE_READ_DATA|FILE_WRITE_DATA);
constexpr DWORD stopAudio=CTL_CODE(FILE_DEVICE_UNKNOWN,0x804,METHOD_BUFFERED,FILE_READ_DATA|FILE_WRITE_DATA);
constexpr DWORD pollChannel=CTL_CODE(FILE_DEVICE_UNKNOWN,0x807,METHOD_BUFFERED,FILE_READ_DATA|FILE_WRITE_DATA);
struct Header { std::uint32_t size,version; };
struct Caps { Header h; std::uint64_t implemented,enabled; std::uint32_t interfaceVersion,hardware,status,reserved; };
struct State {
    Header h;
    std::uint32_t device,audio;
    std::uint64_t generation,received,transmitted,dropped;
    std::uint32_t bound,status;
    std::uint64_t reserved;
};
struct Bind { Header h; std::uint64_t address; GUID callId; std::uint64_t generation; std::uint32_t flags,reserved; };
struct Bound { Header h; std::uint64_t generation; };
struct Report {
    Header h;
    std::uint32_t stage,status,submission,brb,bluetooth,link,packet,format,tx,rx,unit,flags;
};
static_assert(sizeof(Header)==8 && sizeof(Caps)==40 && sizeof(State)==64);
static_assert(sizeof(Bind)==48 && offsetof(Bind,generation)==32 && sizeof(Bound)==16 && sizeof(Report)==56);

HANDLE stopEvent=nullptr;
BOOL WINAPI OnStop(DWORD type) {
    if(type!=CTRL_C_EVENT && type!=CTRL_BREAK_EVENT) return FALSE;
    SetEvent(stopEvent); return TRUE;
}
struct Handle {
    HANDLE value;
    explicit Handle(HANDLE h):value(h){}
    Handle(const Handle&)=delete;
    ~Handle(){if(value && value!=INVALID_HANDLE_VALUE) CloseHandle(value);}
};
struct DeviceList {
    HDEVINFO value;
    ~DeviceList(){if(value!=INVALID_HANDLE_VALUE) SetupDiDestroyDeviceInfoList(value);}
};
[[noreturn]] void fail(const char* action,DWORD code=GetLastError()){
    char message[200]{};
    std::snprintf(message,sizeof(message),"%s: Win32 %lu (0x%08lX)",action,code,code);
    throw std::runtime_error(message);
}
std::wstring findDriver(){
    DeviceList list{SetupDiGetClassDevsW(&DeviceInterface,nullptr,nullptr,DIGCF_PRESENT|DIGCF_DEVICEINTERFACE)};
    if(list.value==INVALID_HANDLE_VALUE) fail("Enumerate private SCO interface");
    std::wstring path;
    for(DWORD index=0;;++index){
        SP_DEVICE_INTERFACE_DATA item{};item.cbSize=sizeof(item);
        if(!SetupDiEnumDeviceInterfaces(list.value,nullptr,&DeviceInterface,index,&item)){
            if(GetLastError()==ERROR_NO_MORE_ITEMS) break;
            fail("Enumerate SCO interface");
        }
        if(!path.empty()) throw std::runtime_error("Multiple present SCO interfaces; refusing ambiguous target.");
        DWORD bytes=0;
        SetupDiGetDeviceInterfaceDetailW(list.value,&item,nullptr,0,&bytes,nullptr);
        if(GetLastError()!=ERROR_INSUFFICIENT_BUFFER || bytes<sizeof(SP_DEVICE_INTERFACE_DETAIL_DATA_W) ||
            bytes>65536) fail("Size private interface path");
        std::vector<BYTE> storage(bytes);
        auto detail=reinterpret_cast<SP_DEVICE_INTERFACE_DETAIL_DATA_W*>(storage.data());
        detail->cbSize=sizeof(*detail);
        if(!SetupDiGetDeviceInterfaceDetailW(list.value,&item,detail,bytes,nullptr,nullptr))
            fail("Get private interface path");
        path=detail->DevicePath;
    }
    if(path.empty()) throw std::runtime_error("No present private SCO interface. Stage a correctly signed driver and explicitly provision its local service.");
    return path;
}
template<class Input,class Output>
Output ioctl(HANDLE device,DWORD code,const Input& input,bool interruptible=true){
    Handle event(CreateEventW(nullptr,TRUE,FALSE,nullptr));
    if(!event.value) fail("Create completion event");
    OVERLAPPED overlapped{};overlapped.hEvent=event.value;
    Output result{};DWORD bytes=0;
    BOOL ok=DeviceIoControl(device,code,const_cast<Input*>(&input),static_cast<DWORD>(sizeof(input)),
        &result,static_cast<DWORD>(sizeof(result)),&bytes,&overlapped);
    if(!ok){
        if(GetLastError()!=ERROR_IO_PENDING) fail("SCO IOCTL");
        if(interruptible){
            HANDLE waits[]={event.value,stopEvent};
            DWORD wait=WaitForMultipleObjects(2,waits,FALSE,INFINITE);
            if(wait!=WAIT_OBJECT_0){
                const DWORD error=wait==WAIT_OBJECT_0+1?ERROR_CANCELLED:GetLastError();
                CancelIoEx(device,&overlapped);
                // Keep every request buffer and event alive until lower I/O drains.
                GetOverlappedResult(device,&overlapped,&bytes,TRUE);
                fail("SCO IOCTL interrupted",error);
            }
        }
        if(!GetOverlappedResult(device,&overlapped,&bytes,TRUE)) fail("Complete SCO IOCTL");
    }
    if(bytes!=sizeof(result)||result.h.size!=sizeof(result)||result.h.version!=1)
        throw std::runtime_error("Unexpected private SCO ABI response.");
    return result;
}
Caps capabilities(HANDLE device,bool interruptible=true){
    return ioctl<Header,Caps>(device,queryCaps,Header{8,1},interruptible);
}
State state(HANDLE device,bool interruptible=true){
    return ioctl<Header,State>(device,queryState,Header{8,1},interruptible);
}
void showState(const State& s){
    std::printf("Device=%u audio_state=%u bound=%u NTSTATUS=0x%08X; PCM verified=false\n",
        s.device,s.audio,s.bound,s.status);
}
void showCaps(const Caps& c){
    std::printf("ABI=%u implemented=0x%llX enabled=0x%llX SCO support=%u NTSTATUS=0x%08X\n",
        c.h.version,static_cast<unsigned long long>(c.implemented),static_cast<unsigned long long>(c.enabled),
        c.hardware,c.status);
}
bool paired(std::uint64_t address){
    BLUETOOTH_DEVICE_SEARCH_PARAMS search{};
    search.dwSize=sizeof(search);search.fReturnAuthenticated=TRUE;
    BLUETOOTH_DEVICE_INFO info{};info.dwSize=sizeof(info);
    HBLUETOOTH_DEVICE_FIND find=BluetoothFindFirstDevice(&search,&info);
    if(!find){
        if(GetLastError()==ERROR_NO_MORE_ITEMS) return false;
        fail("Enumerate paired Bluetooth devices");
    }
    bool found=false;DWORD error=ERROR_NO_MORE_ITEMS;
    do {
        if(info.fAuthenticated && info.Address.ullLong==address){found=true;break;}
        info.dwSize=sizeof(info);
        if(!BluetoothFindNextDevice(find,&info)){error=GetLastError();break;}
    }while(true);
    BluetoothFindDeviceClose(find);
    if(!found && error!=ERROR_NO_MORE_ITEMS) fail("Enumerate paired Bluetooth devices",error);
    return found;
}
std::uint64_t parseAddress(const wchar_t* text){
    std::wstring s(text);
    if(s.size()!=12) throw std::runtime_error("Use exactly 12 hexadecimal Bluetooth address digits.");
    std::uint64_t value=0;
    for(wchar_t c:s){
        unsigned digit;
        if(c>=L'0'&&c<=L'9') digit=static_cast<unsigned>(c-L'0');
        else if(c>=L'a'&&c<=L'f') digit=static_cast<unsigned>(c-L'a'+10);
        else if(c>=L'A'&&c<=L'F') digit=static_cast<unsigned>(c-L'A'+10);
        else throw std::runtime_error("Invalid Bluetooth address.");
        value=(value<<4)|digit;
    }
    if(!value) throw std::runtime_error("Invalid zero address.");
    return value;
}
void provision(bool enable){
    HANDLE raw=nullptr;
    if(!OpenProcessToken(GetCurrentProcess(),TOKEN_QUERY|TOKEN_ADJUST_PRIVILEGES,&raw))
        fail("Open process token");
    Handle token(raw);
    TOKEN_PRIVILEGES p{};p.PrivilegeCount=1;
    if(!LookupPrivilegeValueW(nullptr,L"SeLoadDriverPrivilege",&p.Privileges[0].Luid))
        fail("Lookup load-driver privilege");
    p.Privileges[0].Attributes=SE_PRIVILEGE_ENABLED;
    SetLastError(ERROR_SUCCESS);
    if(!AdjustTokenPrivileges(token.value,FALSE,&p,0,nullptr,nullptr) || GetLastError()!=ERROR_SUCCESS)
        fail("Enable load-driver privilege (administrator required)");
    BLUETOOTH_FIND_RADIO_PARAMS params{};params.dwSize=sizeof(params);
    HANDLE first=nullptr,next=nullptr;
    HBLUETOOTH_RADIO_FIND find=BluetoothFindFirstRadio(&params,&first);
    if(!find) fail("Find Bluetooth radio");
    BOOL more=BluetoothFindNextRadio(find,&next);
    DWORD code=more?ERROR_SUCCESS:GetLastError();
    BluetoothFindRadioClose(find);
    CloseHandle(first);
    if(more){CloseHandle(next);throw std::runtime_error("Multiple radios; select an isolated single-radio test system.");}
    if(code!=ERROR_NO_MORE_ITEMS) fail("Enumerate Bluetooth radios",code);
    BLUETOOTH_LOCAL_SERVICE_INFO info{};
    info.Enabled=enable?TRUE:FALSE;
    wcscpy_s(info.szName,L"DarkHoney SCO qualification");
    code=BluetoothSetLocalServiceInfo(nullptr,&LocalService,0,&info);
    if(code!=ERROR_SUCCESS) fail("Set private local service",code);
    std::puts(enable?"Private service enabled. Query after PnP enumeration.":"Private service disabled.");
}
int qualify(std::uint64_t address){
    if(!paired(address)) throw std::runtime_error("The explicitly selected phone is not paired.");
    Handle device(CreateFileW(findDriver().c_str(),GENERIC_READ|GENERIC_WRITE,0,nullptr,
        OPEN_EXISTING,FILE_FLAG_OVERLAPPED,nullptr));
    if(device.value==INVALID_HANDLE_VALUE) fail("Open private SCO driver (administrator required)");
    const auto c=capabilities(device.value);showCaps(c);
    auto current=state(device.value);
    if(!(c.enabled&8)||c.hardware!=2||c.status||current.bound)
        throw std::runtime_error("Experimental server feature unavailable, radio unsupported, or binding already present.");
    Bind request{{48,1},address,{},current.generation,0,0};
    if(FAILED(CoCreateGuid(&request.callId))) throw std::runtime_error("Create opaque test binding failed.");
    int result=1;
    try {
        current=ioctl<Bind,State>(device.value,bindTarget,request);
        if(!current.bound) throw std::runtime_error("Binding not established.");
        const Bound bound{{16,1},current.generation};
        showState(ioctl<Bound,State>(device.value,registerServer,bound));
        std::puts("SCO server armed. Establish the HFP signaling session, then manually make/answer a test call and select the PC. No samples will be read or written.");
        std::fflush(stdout);
        const auto start=GetTickCount64();
        while(GetTickCount64()-start<120000 && WaitForSingleObject(stopEvent,0)!=WAIT_OBJECT_0){
            const auto p=ioctl<Bound,Report>(device.value,pollChannel,bound);
            if(p.stage!=1||p.status){
                std::printf("stage=%u status=0x%08X submit=0x%08X BRB=0x%08X BT=0x%08X "
                    "link=%u packets=0x%X format=0x%X tx=%u rx=%u unit=%u flags=0x%X\n",
                    p.stage,p.status,p.submission,p.brb,p.bluetooth,p.link,p.packet,p.format,p.tx,p.rx,p.unit,p.flags);
            }
            if(p.status) throw std::runtime_error("Lower SCO operation failed; do not retry automatically.");
            if(p.stage==4){std::puts("Negotiated channel only. PCM remains unverified; closing the test channel.");result=0;break;}
            if(p.stage!=1) throw std::runtime_error("Unexpected SCO qualification stage.");
            if(WaitForSingleObject(stopEvent,50)==WAIT_OBJECT_0) break;
        }
        if(result!=0) std::puts("No qualified channel (timeout or interrupted).");
    } catch(const std::exception& e){
        std::fprintf(stderr,"%s\n",e.what());
    }
    // A canceled BIND can still have completed. Re-read the exclusive
    // handle's generation rather than issuing STOP with a stale request.
    try {
        current=state(device.value,false);showState(current);
        if(current.bound){
            showState(ioctl<Bound,State>(device.value,stopAudio,Bound{{16,1},current.generation},false));
        }
    } catch(const std::exception& e){
        std::fprintf(stderr,"Cleanup failed: %s. Close handle and recover the test system if ownership is uncertain.\n",e.what());
        result=1;
    }
    return result;
}
} // namespace

int wmain(int argc,wchar_t** argv){
    Handle stop(CreateEventW(nullptr,TRUE,FALSE,nullptr));
    if(!stop.value){std::fprintf(stderr,"Unable to create stop event.\n");return 1;}
    stopEvent=stop.value;
    if(!SetConsoleCtrlHandler(OnStop,TRUE)){std::fprintf(stderr,"Unable to register stop handler.\n");return 1;}
    int result=1;
    try {
        if(argc==2 && !wcscmp(argv[1],L"--query")){
            Handle device(CreateFileW(findDriver().c_str(),GENERIC_READ,0,nullptr,OPEN_EXISTING,FILE_FLAG_OVERLAPPED,nullptr));
            if(device.value==INVALID_HANDLE_VALUE) fail("Open private SCO diagnostic interface");
            showCaps(capabilities(device.value));showState(state(device.value));result=0;
        } else if(argc==2 && (!wcscmp(argv[1],L"--provision")||!wcscmp(argv[1],L"--disable"))){
            provision(!wcscmp(argv[1],L"--provision"));result=0;
        } else if(argc==3 && !wcscmp(argv[1],L"--listen")){
            result=qualify(parseAddress(argv[2]));
        } else {
            std::puts("sco-channel-probe --query | --provision | --disable | --listen AABBCCDDEEFF");
            result=argc==1?0:2;
        }
    } catch(const std::exception& e){std::fprintf(stderr,"%s\n",e.what());}
    SetConsoleCtrlHandler(OnStop,FALSE);
    return result;
}
