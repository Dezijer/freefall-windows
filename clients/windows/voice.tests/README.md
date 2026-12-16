# Windows desktop voice controller tests

With the .NET 8 SDK, run this from the repository root:

```sh
dotnet run --project clients/windows/voice.tests/Freefall.Voice.Tests.csproj -c Release
```

The fixture compiles the actual voice controller, not a copy. The tests
substitute a recognizer and speaker so they never open a microphone, play
audio, launch a provider or interact with the desktop. On Windows it also
links the native SAPI implementation to check the production constructor
without invoking audio. They do not verify a speech pack, COM events or
hardware access on an actual Windows install.
