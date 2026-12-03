#pragma once
#include <string>

// Offline protocol/JSON self test: no serial ports are opened.
// Returns the number of failed checks (0 = all good).
int RunSelfTest(const std::string& configPath);

// Prints the Host Link frames that the UI actions would put on the wire.
// Pure documentation/diagnostic output; nothing is transmitted.
void PrintFrameCookbook(const std::string& configPath);
