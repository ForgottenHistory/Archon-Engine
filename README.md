# Archon Engine

A Unity-based game engine for grand strategy games: deterministic simulation underneath, GPU-rendered maps on top.

![Archon-Engine](Promotion-Assets/Images/hero2.png)

Still very heavy WIP as I discover missing features constantly

Personally wouldn't use this state for production, though you can certainly build something cool right now

Currently remaking Hearts of Iron 4 using this project. Repo found [here](https://github.com/ForgottenHistory/hoi4-remade)

**Note:** Game data (maps, scenarios) is not included - you'll need to provide your own or use the StarterKit's template data

## Why

Grand strategy is notorious for being extremely complex. Even for experienced studios it's a daunting task to set everything up. It essentially has given monopoly to Paradox, with only exceptionally few coming close to their quality and scale. And for good reason.

Some extreme hurdles for Paradox-like grand strategy:
- Vector like graphics to scale infinitely
- Create beautiful maps from simple bitmaps/pngs
- Fixed-Point arithmetic & deterministic simulation
- Data oriented design (not OOP)
- AI, Diplomacy, Military, Economy as core pillars
- Modifiers, resources, relations, unit movements, sparse storage
- Modding capability

I could go on.

Archon-Engine is designed to be generic infrastructure, providing everything you need from day 1. You can focus on creating content rather than researching the 1% topics barely anyone knows about.

**This not a dunk on Paradox.** I love their games. I just wish they didn't lag so goddamn much.

**This does NOT mean it will be easy developing.** I've tried my best to make it approachable with Wiki, StarterKit, API page, various docs etc. However Grand Strategy is inherently complex and it will still take a LONG time to get going

I highly recommend using coding agents as it's basically made with and for them

## Installation

```bash
cd YourUnityProject/Assets
git submodule add https://github.com/ForgottenHistory/Archon-Engine.git Archon-Engine
```

Or copy the repository into your project's `Assets/` folder. Then:

1. Open the project and let it import and compile
2. Add the packages `com.unity.nuget.newtonsoft-json` and `com.unity.transport` (**Window → Package Manager → + → Add by name**)
3. Open `Assets/Archon-Engine/Scenes/StarterKit.unity` and press Play

Requires Unity 6000.2+ (developed on 6000.6), URP, Burst and UI Toolkit.

## Documentation

- [Getting Started](Docs/Wiki/Getting-Started.md) - Setup and first steps
- [Your First Game](Docs/Wiki/Your-First-Game.md) - Build a working game
- [Cookbook](Docs/Wiki/Cookbook.md) - Quick API recipes
- [Wiki](Docs/Wiki/) - Feature guides and troubleshooting
- [Feature List](Docs/CURRENT_FEATURES.md) - Everything the engine provides
- [Architecture Overview](Docs/Engine/ARCHITECTURE_OVERVIEW.md) - How it fits together
- [StarterKit](Scripts/StarterKit/README.md) - The example game's code

## Screenshots

![hoi4-remade-1](Promotion-Assets/Images/hoi4_remade_1.png)

![hoi4-remade-1](Promotion-Assets/Images/hoi4_remade_2.png)

Hearts of Iron 4 remade, found [here](https://github.com/ForgottenHistory/hoi4-remade)

![ancient-map-rome](Promotion-Assets/Images/ancient_map_1.png)

![ancient-map-world](Promotion-Assets/Images/ancient_map_2.png)

Undisclosed private game. Using cone shaped map like Imperator Rome

![Flat-Map](Promotion-Assets/Images/flat_map.png)

2D map loaded using Europa Universalis 4 data

![StarterKit](Promotion-Assets/Images/StarterKit.png)

The StarterKit, a small complete game to learn from or start with (template data)

## License

MIT License - See [LICENSE](LICENSE) file for details.
