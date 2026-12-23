# Styling guidelines

How the desktop app (`apps/Yaparr.Desktop`) and the Android app (`apps/Yaparr.Android`) look, and the rules that keep them looking alike. Both are Avalonia, with the same tokens in `App.axaml`, so a screen on a phone and a window on a computer use the same colours, type sizes, corners and layers. The iPhone app compiles the Android screens, so it follows this page too.

The short version: **use a token, not a number or a colour.** If the token you need is not there, add it to both `App.axaml` files and to the tables below, rather than writing a one-off value.

## Principles

- **Quiet and flat.** A calm surface, thin lines, one accent colour. Depth comes from layers (a card on the background, a sheet over the card) and a soft shadow, not from heavy borders or gradients.
- **Light and dark are equal.** Every colour has a value in both themes, and the app follows the system unless the person has chosen one (`ThemeChoice`). Check a change in both.
- **One look, two sizes.** A phone gets bigger touch targets and more padding. The colours, type, corners and icons are the same.
- **Plain words, no jargon.** What the text says is part of the style: short, in everyday words, without internal names (see the other pages of these docs).

## Colours

Colours are brushes in the theme dictionaries of `App.axaml`. Use them by name with `{DynamicResource Name}`. From code, use `AppTheme.Brush("Name")` on the desktop and `Theme.Brush("Name")` on Android: both look the name up in the current theme.

| Name | Light | Dark | For |
|---|---|---|---|
| `AppBg` | `#ECEEF5` | `#0D0E13` | The window behind everything |
| `Surface` | `#FFFFFF` | `#16171E` | Panels and cards |
| `SurfaceRaised` | `#FFFFFF` | `#1E2029` | Menus, sheets, dialogs and pop-ups (above a surface) |
| `Line` | `#E3E6EF` | `#252732` | Hairlines and borders |
| `Ink` | `#161821` | `#ECEEF4` | Text and icons |
| `Muted` | `#6B7280` | `#9AA0AE` | Secondary text, hints, the idle state of an icon |
| `Accent` | `#4F6BED` | `#6E85F5` | The main action, links, what is chosen, focus |
| `AccentHover` | `#3F59D6` | `#8196F8` | The accent under the pointer or pressed |
| `Hover` | `#F3F4FA` | `#1D1F28` | A row or a ghost button under the pointer |
| `Selected` | `#E8ECFE` | `#262B45` | The chosen row |
| `BubbleMine` / `BubbleOther` | `#4F6BED` / `#EEF0F7` | `#5870F0` / `#232530` | Message bubbles |
| `Good` | `#2E9E5B` | `#46C27A` | Working, connected, done |
| `Warn` | `#E38B00` | `#F2A93B` | Something to look at, not broken |
| `Bad` | `#D93B3B` | `#F0605F` | Failed, blocked, destructive |
| `MentionTint` (desktop), `Mention` (Android) | a translucent amber / `#FFF1C2` | a translucent amber / `#4A4220` | The background of a message that mentions you |

Two more brushes are the same in both themes: `Scrim` (`#99000000`) and `ScrimStrong` (`#D8000000`), the dark layer over a picture or a video that text and controls sit on.

Rules:

- **Status is `Good`, `Warn` and `Bad`, and quiet is `Muted`.** Do not use `Brushes.Gray`, `Brushes.Orange`, `Brushes.Green` and their relatives for the app's own interface: they do not change with the theme and they are a different grey and orange from ours. This is why the cloud account window and the network check were changed to use the tokens.
- **White is allowed in three places:** text and icons on `Accent` or on a `Scrim`, and on the coloured circle behind a person's initial (`Border.avatar`).
- **No hex colours in markup**, apart from the exceptions below. A new colour is a new token with a light and a dark value.
- **Exceptions** are colours that belong to the content and not to the interface: the tints of the avatar circles (`Theme.TintFor` on Android, the person's own colour on the desktop), the chess board and its pieces, the whiteboard's pen colours, the dark badge on a speaking avatar, and the black behind a video.

## Type

The font is Inter (`WithInterFont()` in both apps), with the system emoji font for emoji. Sizes are tokens, in pixels:

| Token | Size | For |
|---|---|---|
| `FontMicro` | 10 | Badges and counters inside a small shape |
| `FontCaption` | 11 | Timestamps, the fine print under a control |
| `FontSmall` | 12 | Secondary lines, hints, labels over a field |
| `FontSecondary` | 13 | Details in a list row, the second line of a two-line row |
| `FontBody` | 14 | Messages, buttons, fields, menu items: the default |
| `FontTitle` | 16 | A window or sheet title, a person's name in a header |
| `FontHeading` | 20 | The title of a screen or a tab |
| `FontDisplay` | 26 | A welcome or a first-run screen |

- Weights: regular for text, `SemiBold` for titles, names and the main button, `Bold` only for a screen's display title. Nothing is light or italic.
- Muted text is `Classes="muted"`; a small muted line is `Classes="muted small"`.
- Do not use a size that is not in the table (14.4, 15, 17, 18 and 22 were all in use once and are gone). A glyph that is an emoji or an icon, not text, may have its own size.
- In code, `FontSize = 14` is fine as long as the number is one in the table.

## Corners

| Token | Radius | For |
|---|---|---|
| `RadiusXs` | 4 | Tags, tiny chips, code spans |
| `RadiusSm` | 6 | Small controls, thumbnails, the key in a keyboard shortcut |
| `RadiusMd` | 10 | Buttons, text boxes, menus, list rows, tiles |
| `RadiusLg` | 14 | Cards, panels and dialogs |
| `RadiusXl` | 24 | The top of a bottom sheet |
| `RadiusPill` | fully round | Avatars, round buttons, switches, a thin bar |

A circle is `RadiusPill`, not half of its width, so it stays round when its size changes. A box inside a rounded box uses the same token as the outer box or the next one down, never a bigger one.

## Space

Spacing is a 4-pixel grid: 4, 8, 12, 16, 24 and 32 (`SpaceXs`, `SpaceSm`, `SpaceMd`, `SpaceLg`, `SpaceXl`; the tokens are uniform thicknesses, for the rest write the numbers). Use these everywhere in markup. A gap of 2 is allowed for a hairline between touching things; 6, 10, 14 and 18 have been moved onto the grid and should not come back.

- Space inside a control: 8 to 12 on the desktop, 12 to 16 on Android.
- Space between controls in a row or a column: 8 (4 when they are one group, 16 between groups).
- Edge of a screen: 16.

## Layers

From the back to the front: `AppBg`, `Surface` (a panel or a card, hairline `Line` border, `ElevationLow`), `SurfaceRaised` (menu, sheet, dialog, `ElevationHigh`), and a `Scrim` over a picture. Do not make a layer with a stronger border or a darker fill: change the layer.

- `Border.card`: a surface with a hairline border and a corner of `RadiusLg`.
- `Border.sheet` (Android): a raised layer that comes up from the bottom, with `RadiusXl` on its top corners.
- Dialogs on the desktop are made by `DialogCard`: a raised card, `RadiusLg`, `ElevationHigh`, a close button at the top right, closed by Escape.

## Buttons and fields

- **Lists you choose from** (settings pages, rooms, people): the chosen row is the quiet `Selected` fill with `Ink` text, a row under the pointer is `Hover`. On Android a row that opens a page ends in a chevron.
- **Normal button:** `Hover` fill, `Line` border, `RadiusMd`, `FontBody`. It darkens a shade under the pointer and when pressed, and dips to 97% for 80 ms when pressed.
- **Main action:** `Classes="primary"`: `Accent` fill, white `SemiBold` text. One per screen or dialog. A destructive action is not primary: it is a normal button in `Bad` text, with a confirmation.
- **Quiet action:** `Classes="ghost"`: no fill, `Muted` text, a `Hover` fill under the pointer. For the small buttons in a row of things.
- **Text boxes:** `RadiusMd`, and the border turns `Accent` on focus. On Android a field is filled with `Surface` and edged with `Line`, so it sits on the page and does not look like a hole in it.
- **Empty lists:** one line of what it is and, when there is something to do about it, one button for that ("Add a friend").
- **A page that scrolls under its edge** (the settings pages) fades out at the bottom instead of stopping mid-line.
- **Delivery:** a message nobody was online to receive is shown plainly, not in the red of a failed one. Red is for a send that went wrong.
- **Disabled:** the main action fades to 45% opacity; other buttons use the theme's disabled look.
- **Touch (Android):** a button is at least 44 pixels high and wide, with 12 pixels of padding above and below the text. Rows that can be tapped are at least 48 high. A small icon button gets its size from its padding, not from a bigger icon.

## Icons

Line icons, drawn as a `Path` with `Classes="ic"`: `Ink` stroke, round caps and joins, `Uniform` stretch. Stroke 1.6 and at most 16 wide on the desktop; stroke 1.8 and 18 wide on Android. White on a `primary` button or a lit-up toggle. Do not use emoji for a control (they look different on every phone); emoji are for content, such as a reaction or a status.

## Avatars

A round `Border.avatar`, an initial in white `SemiBold` on a tint, or the person's picture. Sizes: 26 beside a message or a person in a list, 38 in a row of chats, 48 on a profile card.

## Motion

Short and quiet: 80 ms for a press, 220 ms for a fade, never more than 300 ms for something the person is waiting on. A spinner is `Path.spinner`, one turn a second, and only where something is loading. Nothing moves on its own when there is nothing to wait for.

## Desktop and Android, side by side

| | Desktop | Android |
|---|---|---|
| Button padding | 14,7 | 16,12 |
| Text box padding | the control's own | 12,10 |
| Icon | 1.6 stroke, up to 16 | 1.8 stroke, 18 |
| Layers | cards, raised menus and dialogs | cards and bottom sheets (`Border.sheet`) |
| Normal button | `Hover` fill, `Line` border | `SurfaceRaised` fill, no border (there is no hover to show) |
| Pointer states | hover and pressed shades | pressed only |
| Extra tokens | `MentionTint` and the button state brushes | `Mention`, `Border.sheet` |

Everything else, including every colour in the table above, is the same.

## Small windows

The desktop window can be as narrow as 800. Below 960 the sidebar, the chat (320 at least) and the people column no longer fit side by side, so the sidebar folds by itself (nothing is saved, and it comes back when the window is wide again). The button at the left of the chat's header shows it again by hand. Check a new screen at 800 wide, and make sure text that can be long wraps or trims instead of pushing a control out of view.

## Checking a change

Before you commit markup or code that draws:

`StylingRulesTests` runs the searches below for font sizes, corner radii, solid hex colours in markup and named colours in code, so most slips fail the tests. It cannot judge the rest, so also:

1. Look at it in both the light and the dark theme.
2. Search what you wrote for the things that should not be there:
   - `FontSize="` followed by a number, or `FontSize = ` with a number that is not in the type table;
   - `CornerRadius="` followed by a number, where a `Radius` token fits;
   - `#` and six hex digits in markup (a scrim, a tint or media is `Scrim`, `ScrimStrong` or an exception above);
   - `Brushes.Gray`, `Brushes.Orange`, `Brushes.DarkOrange`, `Brushes.SeaGreen`, `Brushes.Firebrick` and the other named colours.
3. On a phone, check that every control you can tap is at least 44 pixels in both directions.
4. If you needed a value that is not in a table, add the token to both `App.axaml` files and to this page.
