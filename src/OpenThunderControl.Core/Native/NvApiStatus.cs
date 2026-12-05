namespace OpenThunderControl.Native;

internal enum NvApiStatus
{
    Ok = 0,
    Error = -1,
    LibraryNotFound = -2,
    NoImplementation = -3,
    ApiNotInitialized = -4,
    InvalidArgument = -5,
    NvidiaDeviceNotFound = -6,
    EndEnumeration = -7,
    InvalidHandle = -8,
    IncompatibleStructVersion = -9,
    HandleInvalidated = -10,
    NotSupported = -104,
    ArgumentExceedMaxSize = -116,
    Timeout = -120,
    DataNotFound = -121,
    RequiresReboot = -124,
    OutOfMemory = -130,
    InvalidCall = -134,
    FunctionNotFound = -136
}
