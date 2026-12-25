# Voice settings

- **Automatic volume (for others):** turns up people with a quiet microphone and down people who are loud, as they talk. Your slider for each person still applies on top.
- **Automatic volume (your microphone):** raises a quiet microphone and lowers a loud one before it is sent. The volume changes only while you talk and is held in pauses.
- **Remove background noise:** on by default. Takes fans, hiss, typing, traffic and other noise out of your microphone, and voice activation then sends only what sounds like speech, so a keyboard or a door does not open your microphone. Turn it off for music or an instrument.
- **Advanced noise suppression:** part of removing background noise; on by default on the computer, off on the phone. A larger neural network (DeepFilterNet3) keeps your voice clearer and also takes out sounds the simpler one lets through, such as barking and crying. It uses more of the processor and memory during a call, and more battery on a phone. Off uses the simpler noise removal (RNNoise). If your device is too slow for it, the simpler one takes over for the rest of the call.
- **Take out keyboard and mouse clicks:** on by default, on the computer. Turns down most of the short, sharp clicks of keys and mouse buttons, on top of noise removal. Adds about 20 ms of delay to your voice. Not needed, and greyed out, while advanced noise suppression is on.
- **Microphone threshold:** your microphone is sent when its level (the bar) goes above the slider and, with background noise removed, it sounds like speech. Move the slider just above the level you see while you are quiet.

See [Voice channels](../voice.md) for how it works underneath.
