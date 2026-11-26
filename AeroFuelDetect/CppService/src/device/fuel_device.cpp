#include "fuel_device.h"

bool FuelDevice::Connect() {
    // TODO: Open the real device connection using configured transport and parameters.
    connected_ = false;
    return connected_;
}
void FuelDevice::Disconnect() { connected_ = false; }
bool FuelDevice::IsConnected() const { return connected_; }
