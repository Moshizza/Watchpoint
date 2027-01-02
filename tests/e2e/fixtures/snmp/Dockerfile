# The network device of E-034 (compose/e2e.yml, service remote-device): the agent and the tools of net-snmp (BSD), on the image of the remote host.
FROM mcr.microsoft.com/dotnet/runtime:10.0-noble@sha256:5248d1fe87c7a74753b99db96a1509850cd22329285e614a2b58a21956ab785d
RUN apt-get update && apt-get install -y --no-install-recommends snmpd snmp iproute2 && rm -rf /var/lib/apt/lists/*
COPY snmpd.conf /etc/snmp/snmpd.conf
ENTRYPOINT ["snmpd", "-f", "-Lo", "-C", "-c", "/etc/snmp/snmpd.conf"]
