namespace Watchpoint.Integration.Modbus.Protocol;

/// <summary>Standard Modbus function codes.</summary>
public static class FunctionCodes
{
    /// <summary>Read Coils (FC 01).</summary>
    public const byte ReadCoils = 0x01;
    /// <summary>Read Discrete Inputs (FC 02).</summary>
    public const byte ReadDiscreteInputs = 0x02;
    /// <summary>Read Holding Registers (FC 03).</summary>
    public const byte ReadHoldingRegisters = 0x03;
    /// <summary>Read Input Registers (FC 04).</summary>
    public const byte ReadInputRegisters = 0x04;
    /// <summary>Write Single Coil (FC 05).</summary>
    public const byte WriteSingleCoil = 0x05;
    /// <summary>Write Single Register (FC 06).</summary>
    public const byte WriteSingleRegister = 0x06;
    /// <summary>Write Multiple Coils (FC 15).</summary>
    public const byte WriteMultipleCoils = 0x0F;
    /// <summary>Write Multiple Registers (FC 16).</summary>
    public const byte WriteMultipleRegisters = 0x10;
}

/// <summary>Exception codes of Modbus answers that the connector tells apart.</summary>
public static class ModbusExceptionCodes
{
    /// <summary>The unit does not have the function.</summary>
    public const byte IllegalFunction = 0x01;
    /// <summary>The unit does not have one of the addresses.</summary>
    public const byte IllegalAddress = 0x02;
    /// <summary>The request itself is refused, e.g. too many registers at once.</summary>
    public const byte IllegalValue = 0x03;
}
