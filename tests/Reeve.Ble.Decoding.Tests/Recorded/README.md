# Recorded advertisements

`switchbot.json` holds the advertisements that the tests of [PySwitchbot](https://github.com/sblibs/pySwitchbot)
3.8.4 feed to its parser, with what that parser returned for each: the model it named and its readings. Home
Assistant's `switchbot` integration uses the same parser. `SwitchBotRecordedAdvertisementTests` decodes every
frame with `SwitchBotDecoder` and compares the readings.

| Field | Meaning |
|---|---|
| `manufacturerData` | Manufacturer data by company identifier (decimal), as hex, without the identifier. |
| `serviceData` | Service data by 128-bit UUID, as hex. |
| `modelHint` | Whether PySwitchbot was told the model, or had it cached, instead of reading it from the frame. |
| `model` | The model PySwitchbot named, or `null`. |
| `readings` | What PySwitchbot's parser returned for the frame. |

The file was written by running PySwitchbot's test suite with its `parse_advertisement_data` wrapped to record
each call. Frames that a test builds with a missing payload (`None`) are left out, because a radio cannot
deliver them.

`ibeacon.json` holds the advertisements in the tests of [ibeacon-ble](https://github.com/Bluetooth-Devices/ibeacon-ble)
1.2.0, the parser Home Assistant's `ibeacon` integration uses, with what that parser returned for each: `beacon`
is `null` when it refused the frame. `IBeaconDecoderTests` compares `IBeaconDecoder` with it.

The frames come from PySwitchbot and ibeacon-ble, which are both under the MIT licence:

```
MIT License

Copyright (c) 2018 Daniel Høyer Iversen
Copyright (c) 2022 J. Nick Koston

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```
