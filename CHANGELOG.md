## [0.2.0] - 2026-12-18

### 🚀 Features

- *(highlight)* Recolour the pieces the next pickaxe blow would hit

### ⚙️ Miscellaneous Tasks

- *(publish)* Add Thunderstore upload workflow
- *(changelog)* Reset cliff.toml to default template
## [0.1.0] - 2026-10-29

### 🚀 Features

- *(highlight)* Glow on mined fragments and put a marker on each one

### 🐛 Bug Fixes

- Write forward slashes in release ZIP entry paths

### 📚 Documentation

- *(readme)* Describe the mod and link its source repository
- *(workflows)* Align the upload callers with the publish template

### ⚙️ Miscellaneous Tasks

- Init
- *(publish)* Call the reusable workflows from orax-modding/publish
- *(thunderstore)* Drop the Thunderstore upload workflow
- Enforce LF line endings via .gitattributes and .editorconfig
- *(ci)* Generate changelog and upload release to GitHub in post-build script
- *(manifest)* Point website_url at the repository and align on BepInExPack 5.4.2351
- *(publish)* Use 7-Zip instead of .NET compression for release archives
- Add .prettierrc.json for code formatting
- *(config)* `HideCryptWater` is now `true` by default
- *(release)* Update README and release assets
- *(release)* Bump version to v0.1.0

### 💼 Other

- Drop the UnityEngine.ProfilerModule reference (MSB3245)
