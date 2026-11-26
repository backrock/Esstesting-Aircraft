#pragma once

class FuelDevice {
public:
    bool Connect();
    void Disconnect();
    bool IsConnected() const;
    // TODO: Add device-specific acquisition and protocol methods after hardware details are confirmed.
private:
    bool connected_ = false;
};
