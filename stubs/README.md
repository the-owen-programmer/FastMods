# Stub assemblies

These are **not** the game's assemblies. Each file here has the same name as one of BONELAB's generated
`MelonLoader/Il2CppAssemblies/*.dll`, but contains only the handful of type and member *declarations* that FastMods
uses (names and signatures, no code, no resources, no attributes). They exist so the mod can be compiled without a
game install, for example on GitHub Actions. They cannot be run and contain nothing of the game's content.

They are generated from the compiled mod by `tools/StubGen`. To regenerate them (after the mod starts using
more of the game's API, or after a game update that changes a signature):

```bash
export BONELAB_DIR="/path/to/BONELAB"   # MelonLoader must have been started once
./tools/make-stubs.sh
```
