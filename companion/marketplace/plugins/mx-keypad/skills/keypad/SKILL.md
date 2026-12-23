---
name: keypad
description: Check MX keypad companion health or explicitly signal a ChatGPT status to the local device.
---

Use mx_health to report companion and Superwhisper availability. Availability does not indicate microphone activity.
Use mx_signal only when the user requests a keypad status. Choose Running for work, Input for attention, or Idle for resting.
A queued signal does not confirm that the hardware displayed it. Do not send prompts, chat names, or project details.
